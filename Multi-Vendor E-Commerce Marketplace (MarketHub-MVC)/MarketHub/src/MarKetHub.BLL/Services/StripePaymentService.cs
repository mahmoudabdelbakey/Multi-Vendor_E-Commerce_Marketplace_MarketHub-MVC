using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using MarketHub.BLL.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stripe;
using Stripe.Checkout;

namespace MarketHub.BLL.Services;

/// <summary>
/// TASK-49 (v2, replaces the file of TASK-48): the REAL payment. Creates a Stripe Checkout Session (hosted payment page) and can expire it.
/// The money goes to the PLATFORM's Stripe account; vendors are paid by the platform later (commission model).
/// Prices come from the order (copied from the database by CheckoutService), never from the browser.
/// The order is NOT marked Paid here: only the signed webhook does that (StripeWebhookService).
/// </summary>
public sealed class StripePaymentService : IPaymentService
{
    private const int MinExpiryMinutes = 30;   // Stripe: a session must live at least 30 minutes
    private const int MaxExpiryMinutes = 24 * 60;

    private readonly StripeOptions _options;
    private readonly ILogger<StripePaymentService> _logger;

    public StripePaymentService(IOptions<StripeOptions> options, ILogger<StripePaymentService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PaymentSessionResult> CreateCheckoutSessionAsync(
        PaymentSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var service = CreateSessionService();
        var currency = request.Currency.ToLowerInvariant();
        var expiryMinutes = Math.Clamp(_options.CheckoutExpiryMinutes, MinExpiryMinutes, MaxExpiryMinutes);

        var options = new SessionCreateOptions
        {
            Mode = "payment",
            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,
            ClientReferenceId = request.OrderId.ToString(),
            CustomerEmail = string.IsNullOrWhiteSpace(request.CustomerEmail) ? null : request.CustomerEmail,
            ExpiresAt = DateTime.UtcNow.AddMinutes(expiryMinutes),
            Metadata = new Dictionary<string, string>
            {
                ["orderId"] = request.OrderId.ToString(),
                ["orderNumber"] = request.OrderNumber
            },
            // The same data on the PaymentIntent, so the payment is easy to find in the Stripe Dashboard.
            PaymentIntentData = new SessionPaymentIntentDataOptions
            {
                Description = $"MarketHub order {request.OrderNumber}",
                Metadata = new Dictionary<string, string>
                {
                    ["orderId"] = request.OrderId.ToString(),
                    ["orderNumber"] = request.OrderNumber
                }
            },
            LineItems = request.Lines.Select(line => new SessionLineItemOptions
            {
                Quantity = line.Quantity,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = currency,
                    UnitAmount = ToMinorUnits(line.UnitPrice),
                    ProductData = new SessionLineItemPriceDataProductDataOptions { Name = SafeName(line.Name) }
                }
            }).ToList()
        };

        // The idempotency key makes a retry of the SAME order return the same session instead of creating a second one.
        var requestOptions = new RequestOptions { IdempotencyKey = $"markethub-order-{request.OrderId}-session" };

        Session session;
        try
        {
            session = await service.CreateAsync(options, requestOptions, ct);
        }
        catch (StripeException ex)
        {
            // Log what Stripe said (never the secret key). The caller (CheckoutService, TASK-51) turns this into a clear message.
            _logger.LogError(ex,
                "Stripe refused to create a Checkout Session for order {OrderNumber}. HTTP {Status}, code {Code}, request {RequestId}.",
                request.OrderNumber, (int)ex.HttpStatusCode, ex.StripeError?.Code, ex.StripeResponse?.RequestId);
            throw;
        }

        _logger.LogInformation("Stripe Checkout Session {SessionId} created for order {OrderNumber}.", session.Id, request.OrderNumber);
        return new PaymentSessionResult(session.Id, session.Url);
    }

    public async Task<Result> ExpireSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Result.Fail("Payment session id is required.");
        }

        var service = CreateSessionService();

        try
        {
            await service.ExpireAsync(sessionId, null, null, ct);
            return Result.Ok("Payment session expired.");
        }
        catch (StripeException ex)
        {
            // Already expired = fine (idempotent). Already completed / paying = NOT fine: the caller must not cancel the order.
            try
            {
                var current = await service.GetAsync(sessionId, null, null, ct);
                if (string.Equals(current.Status, "expired", StringComparison.OrdinalIgnoreCase))
                {
                    return Result.Ok("Payment session was already expired.");
                }
            }
            catch (StripeException)
            {
                // fall through to the failure below
            }

            _logger.LogWarning(ex, "Could not expire Stripe session {SessionId}.", sessionId);
            return Result.Fail("The payment session could not be closed. It may already be paid or in progress.");
        }
    }

    private SessionService CreateSessionService()
    {
        if (string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            throw new InvalidOperationException("Stripe:SecretKey is not configured (use user-secrets or an environment variable).");
        }

        return new SessionService(new StripeClient(_options.SecretKey));
    }

    /// <summary>Catches a programming mistake early with a clear message, before a confusing error comes back from Stripe.</summary>
    private static void ValidateRequest(PaymentSessionRequest request)
    {
        if (request.OrderId <= 0) throw new ArgumentException("Order id is required.", nameof(request));
        if (request.Lines is null || request.Lines.Count == 0) throw new ArgumentException("The order has no lines.", nameof(request));
        if (request.Currency is not { Length: 3 }) throw new ArgumentException("Currency must be a 3-letter code.", nameof(request));

        if (request.Lines.Any(l => l.Quantity < 1 || l.UnitPrice <= 0m))
        {
            throw new ArgumentException("Every line needs a quantity of at least 1 and a price above zero.", nameof(request));
        }

        // Stripe needs ABSOLUTE urls (https://host/...). A relative one is rejected with a generic error.
        foreach (var url in new[] { request.SuccessUrl, request.CancelUrl })
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new ArgumentException("Success and cancel urls must be absolute http(s) addresses.", nameof(request));
            }
        }
    }

    /// <summary>Stripe limits a product name to 250 characters and does not accept an empty one.</summary>
    private static string SafeName(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        if (text.Length == 0) return "Item";
        return text.Length > 250 ? text[..250] : text;
    }

    /// <summary>Stripe amounts are in the smallest unit (cents): 12.34 USD = 1234.</summary>
    private static long ToMinorUnits(decimal amount) =>
        (long)Math.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);
}
