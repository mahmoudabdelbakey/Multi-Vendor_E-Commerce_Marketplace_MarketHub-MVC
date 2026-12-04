using MarketHub.BLL.Interfaces;
using MarketHub.DAL.Constants;
using MarketHub.MVC.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Infrastructure.Dev;

/// <summary>
/// DEVELOPMENT ONLY. The "payment page" of the Fake payment: the customer chooses to pay or to fail.
/// Outside Development every action answers 404, so it can never be used in production.
/// Deleted in TASK-48 (together with Views/DevPayment, FakePaymentService and DevPaymentSimulator).
/// </summary>
[Authorize(Roles = Roles.Customer)]
[Route("dev/pay")]
public sealed class DevPaymentController : AppControllerBase
{
    private readonly IWebHostEnvironment _env;
    private readonly IOrderService _orders;
    private readonly DevPaymentSimulator _simulator;

    public DevPaymentController(IWebHostEnvironment env, IOrderService orders, DevPaymentSimulator simulator)
    {
        _env = env;
        _orders = orders;
        _simulator = simulator;
    }

    [HttpGet("{orderId:int}")]
    public async Task<IActionResult> Index(int orderId, CancellationToken ct)
    {
        if (!_env.IsDevelopment())
        {
            return NotFound();
        }

        var order = await _orders.GetForCustomerAsync(CurrentUserId, orderId, ct);
        if (order is null)
        {
            return NotFound();
        }

        return View(order);
    }

    /// <summary>"Pay": same result as Stripe's checkout.session.completed webhook.</summary>
    [HttpPost("{orderId:int}/pay")]
    public async Task<IActionResult> Pay(int orderId, CancellationToken ct)
    {
        if (!_env.IsDevelopment())
        {
            return NotFound();
        }

        var error = await _simulator.MarkPaidAsync(CurrentUserId, orderId, ct);
        if (error is not null)
        {
            Flash(false, error);
        }

        return RedirectToAction("Success", "Checkout", new { orderId });
    }

    /// <summary>"Fail": the customer leaves the payment page, the order is cancelled and the stock goes back.</summary>
    [HttpPost("{orderId:int}/fail")]
    public async Task<IActionResult> Fail(int orderId, CancellationToken ct)
    {
        if (!_env.IsDevelopment())
        {
            return NotFound();
        }

        var result = await _orders.CancelPendingAsync(CurrentUserId, orderId, ct);
        if (result.NotFound)
        {
            return NotFound();
        }

        Flash(result);
        return RedirectToAction("Cancel", "Checkout", new { orderId });
    }
}
