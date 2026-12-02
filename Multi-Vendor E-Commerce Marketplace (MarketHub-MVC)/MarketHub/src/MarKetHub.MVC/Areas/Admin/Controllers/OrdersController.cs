using MarketHub.BLL.Interfaces;
using MarKetHub.DAL.Enums;
using MarketHub.MVC.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Areas.Admin.Controllers;

/// <summary>TASK-46. Read-only: every order on the platform, filtered by status, plus the order details.</summary>
public class OrdersController : AdminControllerBase
{
    private const int PageSize = 20;

    private readonly IOrderService _orders;

    public OrdersController(IOrderService orders)
    {
        _orders = orders;
    }

    [HttpGet]
    public async Task<IActionResult> Index(OrderStatus? status, int page = 1, CancellationToken ct = default)
    {
        var result = await _orders.ListAllAsync(status, page, PageSize, ct);
        return View(new AdminOrdersViewModel { Status = status, Result = result });
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken ct)
    {
        var order = await _orders.GetForAdminAsync(id, ct);
        return order is null ? NotFound() : View(order);
    }
}
