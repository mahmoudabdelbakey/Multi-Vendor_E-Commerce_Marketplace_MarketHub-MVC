using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using MarketHub.DAL.Data;
using MarKetHub.DAL.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketHub.BLL.Services;

/// <summary>
/// TASK-41 &amp; TASK-42: Customer order history, details, pending-order cancellation,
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

    public async Task<bool> CancelAndReleaseStockAsync(int orderId, string reason, CancellationToken ct = default)
    {
        if (orderId <= 0)
        {
            return false;
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // Atomic guard: only a single caller transitioning PendingPayment -> Cancelled may restore stock.
        var updatedOrders = await _db.Orders
            .Where(o => o.Id == orderId && o.Status == OrderStatus.PendingPayment)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled), ct);

        if (updatedOrders != 1)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        var itemsToRelease = await _db.OrderItems
            .AsNoTracking()
            .Where(i => i.OrderId == orderId)
            .GroupBy(i => i.ProductId)
            .Select(g => new { ProductId = g.Key, Quantity = g.Sum(i => i.Quantity) })
            .OrderBy(x => x.ProductId)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        foreach (var line in itemsToRelease)
        {
            await _db.Products
                .Where(p => p.Id == line.ProductId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.StockQuantity, p => p.StockQuantity + line.Quantity)
                    .SetProperty(p => p.UpdatedAt, _ => now), ct);
        }

        await _db.OrderItems
            .Where(i => i.OrderId == orderId && i.FulfillmentStatus == FulfillmentStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.FulfillmentStatus, FulfillmentStatus.Cancelled), ct);

        var trimmedReason = string.IsNullOrWhiteSpace(reason)
            ? "Order cancelled."
            : reason.Trim();
        if (trimmedReason.Length > 500)
        {
            trimmedReason = trimmedReason[..500];
        }

        await _db.Payments
            .Where(p => p.OrderId == orderId && p.Status == PaymentStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, PaymentStatus.Expired)
                .SetProperty(p => p.FailureMessage, _ => trimmedReason)
                .SetProperty(p => p.CompletedAt, _ => now), ct);

        await tx.CommitAsync(ct);
        _db.ChangeTracker.Clear();

        _logger.LogInformation("Cancelled pending order {OrderId} and released stock ({Reason}).", orderId, trimmedReason);
        return true;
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
                try
                {
                    await _paymentService.ExpireSessionAsync(stale.OpenSessionId, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex,
                        "Could not expire payment session {SessionId} for stale order {OrderId}. Proceeding with cleanup.",
                        stale.OpenSessionId, stale.Id);
                }
            }

            if (await CancelAndReleaseStockAsync(stale.Id, "Expired after pending payment timeout.", ct))
            {
                expiredCount++;
            }
        }

        return expiredCount;
    }

    public async Task<PagedResult<VendorOrderItemDto>> ListItemsForVendorAsync(
        int vendorId, FulfillmentStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        page = page < 1 ? 1 : page;
        pageSize = pageSize < 1 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);

        var query = _db.OrderItems
            .AsNoTracking()
            .Where(i => i.VendorProfileId == vendorId
                && (i.Order.Status == OrderStatus.Paid || i.Order.Status == OrderStatus.Completed));

        if (status.HasValue)
        {
            query = query.Where(i => i.FulfillmentStatus == status.Value);
        }

        var totalCount = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(i => i.Order.CreatedAt)
            .ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(i => new VendorOrderItemDto(
                i.Id,
                i.OrderId,
                i.Order.OrderNumber,
                i.Order.CreatedAt,
                i.ProductId,
                i.ProductNameSnapshot,
                i.Quantity,
                i.UnitPrice,
                i.LineTotal,
                i.FulfillmentStatus,
                i.Order.ShippingFullName,
                i.Order.ShippingPhone,
                i.Order.ShippingAddress,
                i.Order.ShippingCity,
                i.Order.ShippingCountry,
                i.CommissionRecord != null ? i.CommissionRecord.CommissionAmount : null,
                i.CommissionRecord != null ? i.CommissionRecord.VendorNetAmount : null))
            .ToListAsync(ct);

        return new PagedResult<VendorOrderItemDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<Result> UpdateFulfillmentAsync(
        int vendorId, int orderItemId, FulfillmentStatus newStatus, CancellationToken ct = default)
    {
        var item = await _db.OrderItems
            .Include(i => i.Order)
            .FirstOrDefaultAsync(i => i.Id == orderItemId && i.VendorProfileId == vendorId, ct);

        if (item is null)
        {
            return Result.NotFoundResult("Order item not found.");
        }

        if (item.Order.Status != OrderStatus.Paid && item.Order.Status != OrderStatus.Completed)
        {
            return Result.Fail("Only paid orders can be fulfilled.");
        }

        var validTransition = (item.FulfillmentStatus, newStatus) switch
        {
            (FulfillmentStatus.Pending, FulfillmentStatus.Shipped) => true,
            (FulfillmentStatus.Shipped, FulfillmentStatus.Delivered) => true,
            _ => false
        };

        if (!validTransition)
        {
            return Result.Fail($"Cannot change fulfillment status from {item.FulfillmentStatus} to {newStatus}.");
        }

        var now = DateTime.UtcNow;
        item.FulfillmentStatus = newStatus;
        if (newStatus == FulfillmentStatus.Shipped)
        {
            item.ShippedAt = now;
        }
        else if (newStatus == FulfillmentStatus.Delivered)
        {
            item.ShippedAt ??= now;
            item.DeliveredAt = now;
        }

        await _db.SaveChangesAsync(ct);

        if (newStatus == FulfillmentStatus.Delivered && item.Order.Status == OrderStatus.Paid)
        {
            var hasUndelivered = await _db.OrderItems
                .AnyAsync(i => i.OrderId == item.OrderId && i.FulfillmentStatus != FulfillmentStatus.Delivered, ct);

            if (!hasUndelivered)
            {
                item.Order.Status = OrderStatus.Completed;
                await _db.SaveChangesAsync(ct);
            }
        }

        return Result.Ok($"Order item marked as {newStatus}.");
    }

    public async Task<PagedResult<AdminOrderDto>> ListAllAsync(
        OrderStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        page = page < 1 ? 1 : page;
        pageSize = pageSize < 1 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);

        var query = _db.Orders.AsNoTracking();
        if (status.HasValue)
        {
            query = query.Where(o => o.Status == status.Value);
        }

        var totalCount = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(o => o.CreatedAt)
            .ThenByDescending(o => o.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(o => new AdminOrderDto(
                o.Id,
                o.OrderNumber,
                o.Customer.Email ?? string.Empty,
                o.Status,
                o.TotalAmount,
                o.Currency,
                o.CreatedAt,
                o.Items.Sum(i => (int?)i.Quantity) ?? 0,
                o.Items.Select(i => i.VendorProfileId).Distinct().Count()))
            .ToListAsync(ct);

        return new PagedResult<AdminOrderDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<OrderDetailsDto?> GetForAdminAsync(int orderId, CancellationToken ct = default)
    {
        if (orderId <= 0)
        {
            return null;
        }

        return await ProjectOrderDetails(_db.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId))
            .FirstOrDefaultAsync(ct);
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
