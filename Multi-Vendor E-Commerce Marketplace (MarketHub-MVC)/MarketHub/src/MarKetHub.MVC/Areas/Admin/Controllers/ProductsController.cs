using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.MVC.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Areas.Admin.Controllers;

/// <summary>
/// TASK-62. The Super Admin sees every product, can search, hide a product with a reason and restore it.
/// All the actions that change data are POST (the antiforgery filter is global).
/// </summary>
public class ProductsController : AdminControllerBase
{
    private const int PageSize = 20;

    private readonly IAdminService _admin;

    public ProductsController(IAdminService admin)
    {
        _admin = admin;
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? search, int page = 1, CancellationToken ct = default)
    {
        var result = await _admin.ListProductsAsync(search, page, PageSize, ct);
        return View(new AdminProductsViewModel { Result = result, Search = search });
    }

    [HttpPost]
    public async Task<IActionResult> Hide(int id, string? reason, string? search, int page = 1, CancellationToken ct = default)
    {
        // The service checks the reason too; this early check saves a database call.
        if (string.IsNullOrWhiteSpace(reason))
        {
            TempData["Error"] = "A reason is required to hide a product.";
            return RedirectToAction(nameof(Index), new { search, page });
        }

        return Done(await _admin.HideProductAsync(id, reason, ct), search, page);
    }

    [HttpPost]
    public async Task<IActionResult> Restore(int id, string? search, int page = 1, CancellationToken ct = default) =>
        Done(await _admin.RestoreProductAsync(id, ct), search, page);

    /// <summary>Not found -> 404. Otherwise flash the message and go back to the same search and page (Post-Redirect-Get).</summary>
    private IActionResult Done(Result result, string? search, int page)
    {
        if (result.NotFound)
        {
            return NotFound();
        }

        TempData[result.Success ? "Success" : "Error"] = result.Message;
        return RedirectToAction(nameof(Index), new { search, page });
    }
}
