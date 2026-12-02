using MarketHub.BLL.Interfaces;
using MarketHub.DAL.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Controllers;

/// <summary>TASK-41: Customer order history, details, and pending-order cancellation.</summary>
[Authorize(Roles = Roles.Customer)]
public sealed class OrdersController : AppControllerBase
{
    private const int PageSize = 10;

    private readonly IOrderService _orderService;

    public OrdersController(IOrderService orderService) => _orderService = orderService;

    [HttpGet]
    public async Task<IActionResult> Index(int page = 1, CancellationToken ct = default)
    {
        var orders = await _orderService.ListForCustomerAsync(CurrentUserId, page, PageSize, ct);
        return View(orders);
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken ct)
    {
        if (id <= 0)
        {
            return NotFound();
        }

        var order = await _orderService.GetForCustomerAsync(CurrentUserId, id, ct);
        if (order is null)
        {
            return NotFound();
        }

        return View(order);
    }

    [HttpPost]
    public async Task<IActionResult> Cancel(int id, CancellationToken ct)
    {
        if (id <= 0)
        {
            return NotFound();
        }

        var result = await _orderService.CancelPendingAsync(CurrentUserId, id, ct);
        return RedirectWithResult(result, nameof(Details), new { id });
    }
}
