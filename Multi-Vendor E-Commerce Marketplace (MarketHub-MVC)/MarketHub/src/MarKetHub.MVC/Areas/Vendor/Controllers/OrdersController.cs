using MarketHub.BLL.Interfaces;
using MarKetHub.DAL.Enums;
using MarketHub.MVC.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Areas.Vendor.Controllers;

/// <summary>
/// TASK-45. The vendor sees ONLY his own order items and moves each one Pending -> Shipped -> Delivered.
/// <c>VendorId</c> comes from the login (VendorControllerBase), never from the request, so the vendor id can not be forged.
/// </summary>
public class OrdersController : VendorControllerBase
{
    private const int PageSize = 15;

    private readonly IOrderService _orders;

    public OrdersController(ICurrentVendorService currentVendor, IOrderService orders) : base(currentVendor)
    {
        _orders = orders;
    }

    [HttpGet]
    public async Task<IActionResult> Index(FulfillmentStatus? status, int page = 1, CancellationToken ct = default)
    {
        var result = await _orders.ListItemsForVendorAsync(VendorId, status, page, PageSize, ct);
        return View(new VendorOrdersViewModel { Status = status, Result = result });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Ship(int id, CancellationToken ct) =>
        RedirectWithResult(await _orders.UpdateFulfillmentAsync(VendorId, id, FulfillmentStatus.Shipped, ct), nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Deliver(int id, CancellationToken ct) =>
        RedirectWithResult(await _orders.UpdateFulfillmentAsync(VendorId, id, FulfillmentStatus.Delivered, ct), nameof(Index));
}
