using MarketHub.BLL.Interfaces;
using MarketHub.DAL.Data;
using MarKetHub.DAL.Enums;
using Microsoft.EntityFrameworkCore;

namespace MarketHub.MVC.Infrastructure.Dev;

/// <summary>
/// DEVELOPMENT ONLY (TASK-40 / TASK-47). Does what the Stripe webhook does for "checkout.session.completed":
/// Order Paid, Payment Succeeded, one CommissionRecord per item, all in ONE transaction. It lets the whole flow
/// (vendor ships, delivers, customer reviews, dashboard numbers) be tested while the payment is the Fake one.
/// Deleted in TASK-48 together with FakePaymentService.
/// </summary>
public sealed class DevPaymentSimulator
{
    private readonly ApplicationDbContext _db;
    private readonly ICommissionService _commission;
    private readonly ILogger<DevPaymentSimulator> _logger;

    public DevPaymentSimulator(ApplicationDbContext db, ICommissionService commission, ILogger<DevPaymentSimulator> logger)
    {
        _db = db;
        _commission = commission;
        _logger = logger;
    }

    /// <returns>null when the order is now Paid, otherwise the reason it could not be paid.</returns>
    public async Task<string?> MarkPaidAsync(string customerId, int orderId, CancellationToken ct = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.CustomerId == customerId, ct);

        if (order is null)
        {
            return "Order not found.";
        }

        if (order.Status != OrderStatus.PendingPayment)
        {
            return $"This order is already {order.Status}.";
        }

        var payment = order.Payments.OrderByDescending(p => p.Id).FirstOrDefault(p => p.Status == PaymentStatus.Pending);
        if (payment is null)
        {
            return "This order has no pending payment.";
        }

        payment.Status = PaymentStatus.Succeeded;
        payment.StripePaymentIntentId = $"pi_fake_{order.Id}";
        payment.CompletedAt = DateTime.UtcNow;

        order.Status = OrderStatus.Paid;
        order.PaidAt = DateTime.UtcNow;

        try
        {
            await _commission.CreateForOrderAsync(order, ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "No active commission setting. Set a rate in Admin > Commission first.");
            return "No active commission setting exists. Set a rate in Admin > Commission first.";
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        _logger.LogInformation("DEV: order {OrderNumber} marked as Paid by the payment simulator.", order.OrderNumber);
        return null;
    }
}
