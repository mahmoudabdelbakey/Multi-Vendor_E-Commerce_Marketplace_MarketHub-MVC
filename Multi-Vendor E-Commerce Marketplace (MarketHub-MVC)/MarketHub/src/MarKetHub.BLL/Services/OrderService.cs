using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using MarketHub.DAL.Data;
using MarketHub.DAL.Entities;
using MarKetHub.DAL.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketHub.BLL.Services;

/// <summary>
/// TASK-41 & TASK-42: Customer order history, details, pending-order cancellation,
/// and idempotent order cancellation + stock restoration used by customer cancel, webhooks, and cleanup.
/// </summary>
public sealed class OrderService : IOrderService
{
    private const int DefaultPageSize = 10;
    private const int MaxPageSize = 50;

    private readonly ApplicationDbContext _db;
    private readonly IPaymentService _paymentService;
    private readonly ILogger<OrderService> _logger;

    public OrderService(
        ApplicationDbContext db,
        IPaymentService paymentService,
        ILogger<OrderService> logger)
    {
        _db = db;
        _paymentService = paymentService;
        _logger = logger;
    }

    public async Task<PagedResult<OrderSummaryDto>> ListForCustomerAsync(
        string customerId, int page, int pageSize, CancellationToken ct = default)
    {
        page = page < 1 ? 1 : page;
        pageSize = pageSize < 1 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);

        if (string.IsNullOrWhiteSpace(customerId))
        {
            return new PagedResult<OrderSummaryDto>
            {
                Page = page,
                PageSize = pageSize,
                TotalCount = 0
            };
        }

        var query = _db.Orders
            .AsNoTracking()
            .Where(o => o.CustomerId == customerId);

        var totalCount = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(o => o.CreatedAt)
            .ThenByDescending(o => o.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(o => new OrderSummaryDto(
                o.Id,
                o.OrderNumber,
                o.Status,
                o.TotalAmount,
                o.Currency,
                o.CreatedAt,
                o.PaidAt,
                o.Items.Sum(i => (int?)i.Quantity) ?? 0))
            .ToListAsync(ct);

        return new PagedResult<OrderSummaryDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<OrderDetailsDto?> GetForCustomerAsync(
        string customerId, int orderId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(customerId) || orderId <= 0)
        {
            return null;
        }

        return await ProjectOrderDetails(_db.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId && o.CustomerId == customerId))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<Result> CancelPendingAsync(
        string customerId, int orderId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(customerId) || orderId <= 0)
        {
            return Result.NotFoundResult("Order not found.");
        }

        var orderInfo = await _db.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId && o.CustomerId == customerId)
            .Select(o => new
            {
                o.Status,
                OpenSessionId = o.Payments
                    .Where(p => p.Status == PaymentStatus.Pending && p.StripeCheckoutSessionId != null)
                    .OrderByDescending(p => p.Id)
                    .Select(p => p.StripeCheckoutSessionId)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct);

        if (orderInfo is null)
        {
            return Result.NotFoundResult("Order not found.");
        }

        if (orderInfo.Status != OrderStatus.PendingPayment)
        {
            return Result.Fail("Only orders awaiting payment can be cancelled.");
        }

        if (!string.IsNullOrWhiteSpace(orderInfo.OpenSessionId))
        {
            var expireResult = await _paymentService.ExpireSessionAsync(orderInfo.OpenSessionId, ct);
            if (!expireResult.Success)
            {
                var message = string.IsNullOrWhiteSpace(expireResult.Message)
                    ? "We could not cancel the open payment session right now. Please refresh and try again."
                    : expireResult.Message;
                return Result.Fail(message);
            }
        }

        var cancelled = await CancelAndReleaseStockAsync(orderId, "Cancelled by customer.", ct);
        if (cancelled)
        {
            return Result.Ok("Order cancelled and reserved stock has been released.");
        }

        var currentStatus = await _db.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId && o.CustomerId == customerId)
            .Select(o => (OrderStatus?)o.Status)
            .FirstOrDefaultAsync(ct);

        return currentStatus == OrderStatus.Cancelled
            ? Result.Ok("This order is already cancelled.")
            : Result.Fail("Only orders awaiting payment can be cancelled.");
    }

    // ------------------------------------------------------------------ TASK-44: cancel + release stock

    /// <summary>
    /// Cancels a PendingPayment order and gives the reserved stock back.
    /// Idempotent and race-safe: the conditional UPDATE on the order status lets exactly ONE caller win,
    /// so the stock can never be released twice (two webhook deliveries, webhook + customer, ...).
    /// Joins the caller's transaction when one is already open (the webhook runs inside one).
    /// </summary>
    /// <returns>true when THIS call cancelled the order; false when it was not PendingPayment (nothing changed).</returns>
    public async Task<bool> CancelAndReleaseStockAsync(int orderId, string reason, CancellationToken ct = default)
    {
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        var tx = ownsTransaction ? await _db.Database.BeginTransactionAsync(ct) : null;

        try
        {
            var won = await _db.Orders
                .Where(o => o.Id == orderId && o.Status == OrderStatus.PendingPayment)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled), ct);

            if (won == 0)
            {
                return false;
            }

            var message = reason.Length > 500 ? reason[..500] : reason;
            DateTime? now = DateTime.UtcNow;

            await _db.OrderItems
                .Where(i => i.OrderId == orderId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.FulfillmentStatus, FulfillmentStatus.Cancelled), ct);

            await _db.Payments
                .Where(p => p.OrderId == orderId && p.Status == PaymentStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, PaymentStatus.Expired)
                    .SetProperty(p => p.FailureMessage, message)
                    .SetProperty(p => p.CompletedAt, now), ct);

            var lines = await _db.OrderItems.AsNoTracking()
                .Where(i => i.OrderId == orderId)
                .Select(i => new { i.ProductId, i.Quantity })
                .ToListAsync(ct);

            foreach (var line in lines)
            {
                var quantity = line.Quantity;
                await _db.Products
                    .Where(p => p.Id == line.ProductId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.StockQuantity, p => p.StockQuantity + quantity), ct);
            }

            // TASK-39: checkout empties the cart when the order is created, so a cancelled order must give the
            // products back to the customer's cart (payment failed, customer cancelled, or the session expired).
            await RestoreCartAsync(orderId, ct);

            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }

            _logger.LogInformation("Order {OrderId} cancelled and stock released. Reason: {Reason}", orderId, reason);
            return true;
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    /// <summary>Puts the items of a cancelled order back into the customer's cart (adds to an existing line, max 99).</summary>
    private async Task RestoreCartAsync(int orderId, CancellationToken ct)
    {
        const int maxPerLine = 99;

        var customerId = await _db.Orders.AsNoTracking()
            .Where(o => o.Id == orderId)
            .Select(o => o.CustomerId)
            .FirstOrDefaultAsync(ct);

        if (customerId is null)
        {
            return;
        }

        var lines = await _db.OrderItems.AsNoTracking()
            .Where(i => i.OrderId == orderId)
            .GroupBy(i => i.ProductId)
            .Select(g => new { ProductId = g.Key, Quantity = g.Sum(i => i.Quantity) })
            .ToListAsync(ct);

        var productIds = lines.Select(l => l.ProductId).ToList();
        var existing = await _db.CartItems
            .Where(c => c.CustomerId == customerId && productIds.Contains(c.ProductId))
            .ToListAsync(ct);

        foreach (var line in lines)
        {
            var row = existing.FirstOrDefault(c => c.ProductId == line.ProductId);
            if (row is null)
            {
                _db.CartItems.Add(new CartItem
                {
                    CustomerId = customerId,
                    ProductId = line.ProductId,
                    Quantity = Math.Min(line.Quantity, maxPerLine),
                    AddedAt = DateTime.UtcNow
                });
            }
            else
            {
                row.Quantity = Math.Min(row.Quantity + line.Quantity, maxPerLine);
            }
        }

        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ TASK-45: vendor

    /// <summary>The vendor sees ONLY his own items, and only after the order was paid.</summary>
    public async Task<PagedResult<VendorOrderItemDto>> ListItemsForVendorAsync(
        int vendorId, FulfillmentStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var q = _db.OrderItems.AsNoTracking().Where(i =>
            i.VendorProfileId == vendorId
            && (i.Order.Status == OrderStatus.Paid || i.Order.Status == OrderStatus.Completed));

        if (status is { } s)
        {
            q = q.Where(i => i.FulfillmentStatus == s);
        }

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(i => i.Order.CreatedAt).ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(i => new VendorOrderItemDto(
                i.Id, i.OrderId, i.Order.OrderNumber, i.Order.CreatedAt,
                i.ProductId, i.ProductNameSnapshot, i.Quantity, i.UnitPrice, i.LineTotal,
                i.FulfillmentStatus,
                i.Order.ShippingFullName, i.Order.ShippingPhone, i.Order.ShippingAddress,
                i.Order.ShippingCity, i.Order.ShippingCountry,
                i.CommissionRecord != null ? i.CommissionRecord.CommissionAmount : (decimal?)null,
                i.CommissionRecord != null ? i.CommissionRecord.VendorNetAmount : (decimal?)null))
            .ToListAsync(ct);

        return new PagedResult<VendorOrderItemDto> { Items = items, Page = page, PageSize = pageSize, TotalCount = total };
    }

    /// <summary>
    /// Pending -> Shipped -> Delivered, in this order only. The item must belong to the vendor (otherwise "not found",
    /// so one vendor can never touch another vendor's item) and its order must be Paid.
    /// </summary>
    public async Task<Result> UpdateFulfillmentAsync(
        int vendorId, int orderItemId, FulfillmentStatus newStatus, CancellationToken ct = default)
    {
        var item = await _db.OrderItems.AsNoTracking()
            .Where(i => i.Id == orderItemId && i.VendorProfileId == vendorId)
            .Select(i => new { i.Id, i.OrderId, i.FulfillmentStatus, OrderStatus = i.Order.Status })
            .FirstOrDefaultAsync(ct);

        if (item is null)
        {
            return Result.NotFoundResult("Order item not found.");
        }

        if (item.OrderStatus != OrderStatus.Paid)
        {
            return Result.Fail("Only items of paid orders can be shipped or delivered.");
        }

        FulfillmentStatus expectedCurrent;
        switch (newStatus)
        {
            case FulfillmentStatus.Shipped: expectedCurrent = FulfillmentStatus.Pending; break;
            case FulfillmentStatus.Delivered: expectedCurrent = FulfillmentStatus.Shipped; break;
            default: return Result.Fail("This status change is not allowed.");
        }

        if (item.FulfillmentStatus != expectedCurrent)
        {
            return Result.Fail($"An item that is {item.FulfillmentStatus} cannot move to {newStatus}.");
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // Conditional UPDATE: a double click or two browser tabs can not apply the same step twice.
        DateTime? now = DateTime.UtcNow;
        var changed = newStatus == FulfillmentStatus.Shipped
            ? await _db.OrderItems
                .Where(i => i.Id == item.Id && i.VendorProfileId == vendorId && i.FulfillmentStatus == expectedCurrent)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.FulfillmentStatus, newStatus)
                    .SetProperty(i => i.ShippedAt, now), ct)
            : await _db.OrderItems
                .Where(i => i.Id == item.Id && i.VendorProfileId == vendorId && i.FulfillmentStatus == expectedCurrent)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.FulfillmentStatus, newStatus)
                    .SetProperty(i => i.DeliveredAt, now), ct);

        if (changed == 0)
        {
            return Result.Fail("This item was already updated. Refresh the page.");
        }

        if (newStatus == FulfillmentStatus.Delivered)
        {
            await CompleteOrderIfAllDeliveredAsync(item.OrderId, ct);
        }

        await tx.CommitAsync(ct);
        return Result.Ok(newStatus == FulfillmentStatus.Shipped ? "Marked as shipped." : "Marked as delivered.");
    }

    /// <summary>The order becomes Completed when every item that was not cancelled is Delivered.</summary>
    private async Task CompleteOrderIfAllDeliveredAsync(int orderId, CancellationToken ct)
    {
        var allDelivered = await _db.OrderItems.AsNoTracking()
            .Where(i => i.OrderId == orderId && i.FulfillmentStatus != FulfillmentStatus.Cancelled)
            .AllAsync(i => i.FulfillmentStatus == FulfillmentStatus.Delivered, ct);

        if (allDelivered)
        {
            await _db.Orders
                .Where(o => o.Id == orderId && o.Status == OrderStatus.Paid)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Completed), ct);
        }
    }
    // ------------------------------------------------------------------ TASK-46: admin

    public async Task<PagedResult<AdminOrderDto>> ListAllAsync(
        OrderStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var q = _db.Orders.AsNoTracking().AsQueryable();
        if (status is { } s)
        {
            q = q.Where(o => o.Status == s);
        }

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(o => new AdminOrderDto(
                o.Id, o.OrderNumber, o.Customer.Email ?? string.Empty, o.Status, o.TotalAmount, o.Currency,
                o.CreatedAt, o.Items.Count, o.Items.Select(i => i.VendorProfileId).Distinct().Count()))
            .ToListAsync(ct);

        return new PagedResult<AdminOrderDto> { Items = items, Page = page, PageSize = pageSize, TotalCount = total };
    }

    public async Task<OrderDetailsDto?> GetForAdminAsync(int orderId, CancellationToken ct = default)
    {
        var o = await _db.Orders.AsNoTracking()
            .Include(x => x.Customer)
            .Include(x => x.Items).ThenInclude(i => i.Vendor)
            .FirstOrDefaultAsync(x => x.Id == orderId, ct);

        if (o is null)
        {
            return null;
        }

        return new OrderDetailsDto(
            o.Id, o.OrderNumber, o.Status, o.TotalAmount, o.Currency, o.CreatedAt, o.PaidAt,
            new ShippingInfo
            {
                FullName = o.ShippingFullName,
                Phone = o.ShippingPhone,
                Address = o.ShippingAddress,
                City = o.ShippingCity,
                Country = o.ShippingCountry
            },
            o.Customer.FullName,
            o.Customer.Email ?? string.Empty,
            o.Items
                .OrderBy(i => i.VendorProfileId).ThenBy(i => i.Id)
                .Select(i => new OrderItemDto(
                    i.Id, i.ProductId, i.ProductNameSnapshot, i.VendorProfileId, i.Vendor.StoreName,
                    i.UnitPrice, i.Quantity, i.LineTotal, i.FulfillmentStatus, i.ShippedAt, i.DeliveredAt))
                .ToList());
    }

    public async Task<int> ExpireStalePendingOrdersAsync(TimeSpan olderThan, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - olderThan;

        var staleOrders = await _db.Orders
            .AsNoTracking()
            .Where(o => o.Status == OrderStatus.PendingPayment && o.CreatedAt <= cutoff)
            .OrderBy(o => o.Id)
            .Select(o => new
            {
                o.Id,
                OpenSessionId = o.Payments
                    .Where(p => p.Status == PaymentStatus.Pending && p.StripeCheckoutSessionId != null)
                    .OrderByDescending(p => p.Id)
                    .Select(p => p.StripeCheckoutSessionId)
                    .FirstOrDefault()
            })
            .ToListAsync(ct);

        var expiredCount = 0;

        foreach (var stale in staleOrders)
        {
            if (!string.IsNullOrWhiteSpace(stale.OpenSessionId))
            {
                // TASK-42: if the payment session can NOT be closed, the customer may be paying right now (or has paid and
                // the webhook is late). Cancelling then would charge him for a cancelled order, so leave it for the next run.
                try
                {
                    var expire = await _paymentService.ExpireSessionAsync(stale.OpenSessionId, ct);
                    if (!expire.Success)
                    {
                        _logger.LogWarning(
                            "Payment session {SessionId} of stale order {OrderId} could not be expired ({Message}). Order left untouched.",
                            stale.OpenSessionId, stale.Id, expire.Message);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex,
                        "Could not expire payment session {SessionId} for stale order {OrderId}. Order left untouched.",
                        stale.OpenSessionId, stale.Id);
                    continue;
                }
            }

            if (await CancelAndReleaseStockAsync(stale.Id, "Expired after pending payment timeout.", ct))
            {
                expiredCount++;
            }
        }

        return expiredCount;
    }



    private static IQueryable<OrderDetailsDto> ProjectOrderDetails(IQueryable<DAL.Entities.Order> query) =>
        query.Select(o => new OrderDetailsDto(
            o.Id,
            o.OrderNumber,
            o.Status,
            o.TotalAmount,
            o.Currency,
            o.CreatedAt,
            o.PaidAt,
            new ShippingInfo
            {
                FullName = o.ShippingFullName,
                Phone = o.ShippingPhone,
                Address = o.ShippingAddress,
                City = o.ShippingCity,
                Country = o.ShippingCountry
            },
            o.Customer.FullName,
            o.Customer.Email ?? string.Empty,
            o.Items
                .OrderBy(i => i.Vendor.StoreName)
                .ThenBy(i => i.Id)
                .Select(i => new OrderItemDto(
                    i.Id,
                    i.ProductId,
                    i.ProductNameSnapshot,
                    i.VendorProfileId,
                    i.Vendor.StoreName,
                    i.UnitPrice,
                    i.Quantity,
                    i.LineTotal,
                    i.FulfillmentStatus,
                    i.ShippedAt,
                    i.DeliveredAt))
                .ToList()));
}
