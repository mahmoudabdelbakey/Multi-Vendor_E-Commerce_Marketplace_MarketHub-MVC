using MarketHub.BLL.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Areas.Vendor.Controllers;

/// <summary>
/// TASK-38. The vendor's start page: sales, commission, net earnings, product counts, order progress and the latest items.
/// Read only. Every number comes from VendorService.GetDashboardAsync(VendorId): the vendor id is the logged-in vendor's,
/// so the page can never show the figures of another vendor. Nothing is posted here.
/// </summary>
public class DashboardController : VendorControllerBase
{
    private readonly IVendorService _vendors;

    public DashboardController(IVendorService vendors, ICurrentVendorService currentVendor) : base(currentVendor)
    {
        _vendors = vendors;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var dashboard = await _vendors.GetDashboardAsync(VendorId, ct);
        return View(dashboard);
    }
}
