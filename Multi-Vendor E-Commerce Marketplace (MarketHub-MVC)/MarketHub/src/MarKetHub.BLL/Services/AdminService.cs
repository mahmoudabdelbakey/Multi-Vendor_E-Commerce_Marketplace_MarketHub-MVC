using MarKetHub.DAL.Enums;
using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using MarketHub.DAL.Data;
using Microsoft.EntityFrameworkCore;

namespace MarketHub.BLL.Services;

/// <summary>
/// TASK-61 / TASK-62. Super Admin only: platform-wide numbers and product moderation.
/// The controllers are protected by the SuperAdminOnly policy; this service does not check roles itself.
/// </summary>
public class AdminService : IAdminService
{
    private const int TopVendorCount = 5;
    private const int MaxReasonLength = 500;

    private readonly ApplicationDbContext _db;

    public AdminService(ApplicationDbContext db)
    {
        _db = db;
    }

    // ------------------------------------------------------------------ TASK-61: dashboard

    public async Task<AdminDashboardDto> GetDashboardAsync(CancellationToken ct = default)
    {
        // Vendors by status.
        var vendors = _db.VendorProfiles.AsNoTracking();
        var totalVendors = await vendors.CountAsync(ct);
        var pendingVendors = await vendors.CountAsync(v => v.Status == VendorStatus.Pending, ct);
        var approvedVendors = await vendors.CountAsync(v => v.Status == VendorStatus.Approved, ct);
        var suspendedVendors = await vendors.CountAsync(v => v.Status == VendorStatus.Suspended, ct);

        // Products and users.
        var products = _db.Products.AsNoTracking();
        var totalProducts = await products.CountAsync(ct);
        var activeProducts = await products.CountAsync(p => p.IsActive, ct);
        var registeredUsers = await _db.Users.CountAsync(ct);

        // Orders by status. The grouping is done in SQL, the zero rows are added here so the table is always complete.
        var orders = _db.Orders.AsNoTracking();
        var totalOrders = await orders.CountAsync(ct);
        var paidOrders = await orders.CountAsync(
            o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Completed, ct);

        var grouped = await orders
            .GroupBy(o => o.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var byStatus = Enum.GetValues<OrderStatus>()
            .Select(s => new StatusCountDto(s.ToString(), grouped.FirstOrDefault(x => x.Status == s)?.Count ?? 0))
            .ToList();

        // Money: the same rule as the vendor dashboard. Only paid orders count, and cancelled items do not.
        var paidItems = PaidItems();
        var gross = await paidItems.SumAsync(i => (decimal?)i.LineTotal, ct) ?? 0m;
        var commission = await _db.CommissionRecords.AsNoTracking()
            .Where(r => r.Status == CommissionStatus.Recorded)
            .SumAsync(r => (decimal?)r.CommissionAmount, ct) ?? 0m;

        var topVendors = await GetTopVendorsAsync(paidItems, ct);
        var last7Days = await GetLast7DaysAsync(ct);

        return new AdminDashboardDto(
            totalVendors, pendingVendors, approvedVendors, suspendedVendors,
            totalProducts, activeProducts, registeredUsers,
            totalOrders, paidOrders, gross, commission,
            topVendors, last7Days, byStatus);
    }

    /// <summary>Order items of paid (or completed) orders that were not cancelled.</summary>
    private IQueryable<MarketHub.DAL.Entities.OrderItem> PaidItems() =>
        _db.OrderItems.AsNoTracking().Where(i =>
            (i.Order.Status == OrderStatus.Paid || i.Order.Status == OrderStatus.Completed)
            && i.FulfillmentStatus != FulfillmentStatus.Cancelled);

    private async Task<IReadOnlyList<TopVendorDto>> GetTopVendorsAsync(
        IQueryable<MarketHub.DAL.Entities.OrderItem> paidItems, CancellationToken ct)
    {
        var top = await paidItems
            .GroupBy(i => i.VendorProfileId)
            .Select(g => new { VendorId = g.Key, Gross = g.Sum(x => x.LineTotal) })
            .OrderByDescending(x => x.Gross)
            .Take(TopVendorCount)
            .ToListAsync(ct);

        if (top.Count == 0)
        {
            return Array.Empty<TopVendorDto>();
        }

        var ids = top.Select(x => x.VendorId).ToList();

        var names = await _db.VendorProfiles.AsNoTracking()
            .Where(v => ids.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, v => v.StoreName, ct);

        var commissions = await _db.CommissionRecords.AsNoTracking()
            .Where(r => r.Status == CommissionStatus.Recorded && ids.Contains(r.VendorProfileId))
            .GroupBy(r => r.VendorProfileId)
            .Select(g => new { VendorId = g.Key, Amount = g.Sum(x => x.CommissionAmount) })
            .ToDictionaryAsync(x => x.VendorId, x => x.Amount, ct);

        return top
            .Select(x => new TopVendorDto(
                names.GetValueOrDefault(x.VendorId, "(deleted store)"),
                x.Gross,
                commissions.GetValueOrDefault(x.VendorId, 0m)))
            .ToList();
    }

    /// <summary>Revenue of the last 7 UTC days (today included). Days without sales are returned with 0.</summary>
    private async Task<IReadOnlyList<DailyRevenueDto>> GetLast7DaysAsync(CancellationToken ct)
    {
        var from = DateTime.UtcNow.Date.AddDays(-6);

        var rows = await PaidItems()
            .Where(i => i.Order.PaidAt != null && i.Order.PaidAt >= from)
            .Select(i => new { PaidAt = i.Order.PaidAt!.Value, i.LineTotal })
            .ToListAsync(ct);

        var perDay = rows
            .GroupBy(r => r.PaidAt.Date)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.LineTotal));

        return Enumerable.Range(0, 7)
            .Select(offset => from.AddDays(offset))
            .Select(day => new DailyRevenueDto(day, perDay.GetValueOrDefault(day, 0m)))
            .ToList();
    }

    // ------------------------------------------------------------------ TASK-62: product moderation

    public async Task<PagedResult<AdminProductDto>> ListProductsAsync(
        string? search, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var q = _db.Products.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            q = q.Where(p => p.Name.Contains(term) || p.Vendor.StoreName.Contains(term));
        }

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(p => p.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(p => new AdminProductDto(
                p.Id, p.Name, p.Vendor.StoreName, p.Category.Name, p.Price, p.StockQuantity, p.IsActive,
                p.ModerationReason))
            .ToListAsync(ct);

        return new PagedResult<AdminProductDto> { Items = items, Page = page, PageSize = pageSize, TotalCount = total };
    }

    public async Task<Result> HideProductAsync(int productId, string reason, CancellationToken ct = default)
    {
        reason = (reason ?? string.Empty).Trim();
        if (reason.Length == 0)
        {
            return Result.Fail("A reason is required to hide a product.");
        }

        if (reason.Length > MaxReasonLength)
        {
            return Result.Fail($"The reason cannot be longer than {MaxReasonLength} characters.");
        }

        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId, ct);
        if (product is null)
        {
            return Result.NotFoundResult("Product not found.");
        }

        product.IsActive = false;
        product.ModerationReason = reason;
        product.ModeratedAt = DateTime.UtcNow;
        product.UpdatedAt = DateTime.UtcNow;

        return await SaveAsync($"\"{product.Name}\" was hidden from the store.", ct);
    }

    public async Task<Result> RestoreProductAsync(int productId, CancellationToken ct = default)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId, ct);
        if (product is null)
        {
            return Result.NotFoundResult("Product not found.");
        }

        product.IsActive = true;
        product.ModerationReason = null;
        product.ModeratedAt = null;
        product.UpdatedAt = DateTime.UtcNow;

        return await SaveAsync($"\"{product.Name}\" is visible in the store again.", ct);
    }

    /// <summary>Kept because it is part of the frozen contract. Hiding needs a reason, so it goes through HideProductAsync.</summary>
    public Task<Result> SetProductActiveAsync(int productId, bool isActive, CancellationToken ct = default) =>
        isActive
            ? RestoreProductAsync(productId, ct)
            : Task.FromResult(Result.Fail("A reason is required to hide a product."));

    private async Task<Result> SaveAsync(string successMessage, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return Result.Ok(successMessage);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Products have a RowVersion: the vendor edited the same product at the same moment.
            return Result.Fail("The product was changed by someone else a moment ago. Reload the page and try again.");
        }
    }
}
