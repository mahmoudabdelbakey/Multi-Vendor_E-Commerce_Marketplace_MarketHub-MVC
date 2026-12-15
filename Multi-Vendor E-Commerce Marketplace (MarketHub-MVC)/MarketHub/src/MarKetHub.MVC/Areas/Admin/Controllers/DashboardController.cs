using MarketHub.BLL.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Areas.Admin.Controllers;

/// <summary>TASK-61. The Super Admin landing page: platform numbers, top vendors and the last 7 days.</summary>
public class DashboardController : AdminControllerBase
{
    private readonly IAdminService _admin;

    public DashboardController(IAdminService admin)
    {
        _admin = admin;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        View(await _admin.GetDashboardAsync(ct));
}
