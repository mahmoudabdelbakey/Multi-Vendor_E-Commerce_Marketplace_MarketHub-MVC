using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Options;
using MarketHub.DAL.Data;
using MarketHub.DAL.Entities;
using MarKetHub.DAL.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stripe;
using Stripe.Checkout;

namespace MarketHub.BLL.Services;

/// <summary>
/// TASK-27 receive + store, TASK-43 (paid + commissions), TASK-44 (expired / failed).
/// The ONLY place where an order becomes Paid. Everything (event row + order + payment + commissions) is ONE transaction:
/// any exception rolls it all back, Stripe retries, and a half-applied state can not exist.
/// Idempotent: the UNIQUE index on StripeEventId makes a second delivery of the same event a no-op.
/// </summary>
public class StripeWebhookService : IStripeWebhookService
{
    private readonly ApplicationDbContext _db;
    private readonly ICommissionService _commission;
    private readonly IOrderService _orders;
    private readonly StripeOptions _options;
    private readonly ILogger<StripeWebhookService> _logger;

    public StripeWebhookService(
        ApplicationDbContext db, ICommissionService commission,
        IOrderService orders,
        IOptions<StripeOptions> options, ILogger<StripeWebhookService> logger)
    {
        _db = db;
        _commission = commission;
        _orders = orders;
        _options = options.Value;
        _logger = logger;
    }

    public async Task HandleAsync(string rawJson, string signatureHeader, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.WebhookSecret))
        {
            throw new InvalidOperationException("Stripe:WebhookSecret is not configured.");
        }

        // Throws StripeException when the signature is wrong or the payload is malformed -> the controller answers 400.
        var stripeEvent = EventUtility.ConstructEvent(
            rawJson, signatureHeader, _options.WebhookSecret, throwOnApiVersionMismatch: false);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        _db.StripeWebhookEvents.Add(new StripeWebhookEvent
        {
            StripeEventId = stripeEvent.Id,
            EventType = stripeEvent.Type,
            ProcessedAt = DateTime.UtcNow
        });

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbExceptionHelper.IsUniqueViolation(ex))
        {
            _logger.LogInformation("Stripe event {EventId} was already received. Ignoring the duplicate.", stripeEvent.Id);
            return; // answer 200, no side effects
        }

        var session = stripeEvent.Data.Object as Session;

        switch (stripeEvent.Type)
        {
            case "checkout.session.completed" when session is not null:
                // A delayed payment method completes the session as "unpaid": wait for async_payment_succeeded.
                if (string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
                {
                    await MarkPaidAsync(session, ct);
                }

                break;

            case "checkout.session.async_payment_succeeded" when session is not null:
                await MarkPaidAsync(session, ct);
                break;

            case "checkout.session.expired" when session is not null:
            case "checkout.session.async_payment_failed" when session is not null:
                await CancelAsync(session, stripeEvent.Type, ct);
                break;

            default:
                _logger.LogInformation("Stripe event {Type} ({EventId}) stored.", stripeEvent.Type, stripeEvent.Id);
                break;
        }

        await _db.SaveChangesAsync(ct); // order + payment + commission rows, together with the event row
        await tx.CommitAsync(ct);
    }

    // ------------------------------------------------------------------ TASK-43: paid

    private async Task MarkPaidAsync(Session session, CancellationToken ct)
    {
        var payment = await FindPaymentAsync(session, ct);
        if (payment is null)
        {
            _logger.LogWarning("Stripe session {SessionId} does not belong to any order. Ignored.", session.Id);
            return;
        }

        var order = payment.Order;

        if (order.Status is OrderStatus.Paid or OrderStatus.Completed)
        {
            return; // already applied: a second event for the same order is a no-op
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            // The customer paid a session after we cancelled the order. Needs a manual refund (refunds are not in the MVP).
            _logger.LogCritical(
                "Order {OrderNumber} was paid in Stripe session {SessionId} AFTER it was cancelled. Manual refund required.",
                order.OrderNumber, session.Id);
            return;
        }

        // Defence in depth (TASK-44): the money Stripe collected must equal the order we stored.
        var expectedMinor = (long)Math.Round(order.TotalAmount * 100m, 0, MidpointRounding.AwayFromZero);
        if (session.AmountTotal != expectedMinor ||
            !string.Equals(session.Currency, order.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "Amount/currency mismatch for order {OrderNumber}: expected {Expected} {Currency}, Stripe reported {Actual} {ActualCurrency}.",
                order.OrderNumber, expectedMinor, order.Currency, session.AmountTotal, session.Currency);
            throw new WebhookProcessingException("The paid amount does not match the order total.");
        }

        payment.Status = PaymentStatus.Succeeded;
        payment.StripePaymentIntentId = session.PaymentIntentId;
        payment.CompletedAt = DateTime.UtcNow;

        order.Status = OrderStatus.Paid;
        order.PaidAt = DateTime.UtcNow;

        try
        {
            // One CommissionRecord per item with the rate snapshot. Joins THIS transaction (saved by HandleAsync).
            await _commission.CreateForOrderAsync(order, ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Could not create commission records for order {OrderNumber}.", order.OrderNumber);
            throw new WebhookProcessingException("No active commission setting exists. The payment can not be confirmed yet.");
        }

        _logger.LogInformation("Order {OrderNumber} marked as Paid.", order.OrderNumber);
    }

    // ------------------------------------------------------------------ TASK-44: expired / failed

    private async Task CancelAsync(Session session, string eventType, CancellationToken ct)
    {
        var payment = await FindPaymentAsync(session, ct);
        if (payment is null)
        {
            _logger.LogWarning("Stripe session {SessionId} does not belong to any order. Ignored.", session.Id);
            return;
        }

        var failed = eventType == "checkout.session.async_payment_failed";
        var reason = failed ? "Asynchronous payment failed." : "Checkout session expired.";

        // Only a PendingPayment order can be cancelled: an order that is already Paid stays Paid.
        var cancelled = await _orders.CancelAndReleaseStockAsync(payment.OrderId, reason, ct);

        if (cancelled && failed)
        {
            payment.Status = PaymentStatus.Failed; // CancelAndReleaseStock marks it Expired; a failed payment is more precise
        }
    }

    private async Task<Payment?> FindPaymentAsync(Session session, CancellationToken ct)
    {
        var payment = await _db.Payments
            .Include(p => p.Order).ThenInclude(o => o.Items)
            .FirstOrDefaultAsync(p => p.StripeCheckoutSessionId == session.Id, ct);

        if (payment is not null)
        {
            return payment;
        }

        // Fallback: the webhook arrived before the session id was saved. The order id travels inside the session.
        string? orderIdText = session.ClientReferenceId;
        if (string.IsNullOrEmpty(orderIdText) && session.Metadata is not null)
        {
            session.Metadata.TryGetValue("orderId", out orderIdText);
        }

        if (!int.TryParse(orderIdText, out var orderId))
        {
            return null;
        }

        payment = await _db.Payments
            .Include(p => p.Order).ThenInclude(o => o.Items)
            .Where(p => p.OrderId == orderId)
            .OrderByDescending(p => p.Id)
            .FirstOrDefaultAsync(ct);

        if (payment is not null && payment.StripeCheckoutSessionId is null)
        {
            payment.StripeCheckoutSessionId = session.Id;
        }

        return payment;
    }
}
