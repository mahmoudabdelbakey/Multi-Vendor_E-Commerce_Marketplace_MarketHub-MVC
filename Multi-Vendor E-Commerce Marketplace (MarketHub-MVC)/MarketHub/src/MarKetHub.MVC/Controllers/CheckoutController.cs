using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using MarketHub.DAL.Constants;
using MarKetHub.DAL.Enums;
using MarketHub.MVC.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketHub.MVC.Controllers;

/// <summary>TASK-40: Shipping details capture and payment result pages.</summary>
[Authorize(Roles = Roles.Customer)]
public sealed class CheckoutController : AppControllerBase
{
    private readonly ICartService _cartService;
    private readonly ICheckoutService _checkoutService;
    private readonly IOrderService _orderService;
    private readonly IConfiguration _configuration;

    public CheckoutController(
        ICartService cartService,
        ICheckoutService checkoutService,
        IOrderService orderService,
        IConfiguration configuration)
    {
        _cartService = cartService;
        _checkoutService = checkoutService;
        _orderService = orderService;
        _configuration = configuration;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var cart = await _cartService.GetCartAsync(CurrentUserId, ct);
        if (cart.IsEmpty)
        {
            Flash(false, "Your cart is empty.");
            return RedirectToAction("Index", "Cart");
        }

        if (cart.HasUnavailable)
        {
            Flash(false, "Please remove unavailable items or adjust quantities before checking out.");
            return RedirectToAction("Index", "Cart");
        }

        return View(new CheckoutViewModel { Cart = cart });
    }

    [HttpPost]
    public async Task<IActionResult> Index(CheckoutViewModel model, CancellationToken ct)
    {
        var cart = await _cartService.GetCartAsync(CurrentUserId, ct);
        if (cart.IsEmpty)
        {
            Flash(false, "Your cart is empty.");
            return RedirectToAction("Index", "Cart");
        }

        if (!ModelState.IsValid)
        {
            model.Cart = cart;
            return View(model);
        }

        var successBase = BuildReturnUrl(nameof(Success));
        var cancelBase = BuildReturnUrl(nameof(Cancel));

        var successUrl = $"{successBase}?orderId={{ORDER_ID}}";
        var cancelUrl = $"{cancelBase}?orderId={{ORDER_ID}}";

        var shipping = new ShippingInfo
        {
            FullName = model.FullName,
            Phone = model.Phone,
            Address = model.Address,
            City = model.City,
            Country = model.Country
        };

        var result = await _checkoutService.CreateOrderAndSessionAsync(
            CurrentUserId, shipping, successUrl, cancelUrl, ct);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Value))
        {
            var errorMessage = string.IsNullOrWhiteSpace(result.Message)
                ? "Unable to start checkout. Please try again."
                : result.Message;

            Flash(false, errorMessage);
            var refreshedCart = await _cartService.GetCartAsync(CurrentUserId, ct);
            if (refreshedCart.IsEmpty)
            {
                return RedirectToAction("Index", "Cart");
            }

            model.Cart = refreshedCart;
            return View(model);
        }

        return Redirect(result.Value);
    }

    private string BuildReturnUrl(string action)
    {
        var path = Url.Action(action, "Checkout") ?? $"/Checkout/{action}";
        var publicBaseUrl = _configuration["App:PublicBaseUrl"];

        if (Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var configuredBase)
            && (configuredBase.Scheme == Uri.UriSchemeHttps || configuredBase.Scheme == Uri.UriSchemeHttp)
            && !string.IsNullOrWhiteSpace(configuredBase.Host))
        {
            var baseWithTrailingSlash = new Uri(configuredBase.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
            return new Uri(baseWithTrailingSlash, path.TrimStart('/')).AbsoluteUri;
        }

        // Development fallback; production requires App:PublicBaseUrl for proxy-safe absolute links.
        return Url.Action(action, "Checkout", null, Request.Scheme)
            ?? $"{Request.Scheme}://{Request.Host}{path}";
    }

    [HttpGet]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)] // always show the CURRENT state
    public async Task<IActionResult> Success(int orderId, CancellationToken ct)
    {
        if (orderId <= 0)
        {
            return NotFound();
        }

        var order = await _orderService.GetForCustomerAsync(CurrentUserId, orderId, ct);
        if (order is null)
        {
            return NotFound();
        }

        return View(order);
    }

    /// <summary>
    /// TASK-50. The Success page calls this every few seconds while the payment is not confirmed yet.
    /// Stripe sends the customer back BEFORE its webhook always arrives, so "PendingPayment" right after paying is normal.
    /// Only the owner of the order gets an answer (other customers get 404, like everywhere else).
    /// </summary>
    [HttpGet]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Status(int orderId, CancellationToken ct)
    {
        if (orderId <= 0)
        {
            return NotFound();
        }

        var order = await _orderService.GetForCustomerAsync(CurrentUserId, orderId, ct);
        if (order is null)
        {
            return NotFound();
        }

        return Json(new
        {
            status = order.Status.ToString(),
            settled = order.Status != OrderStatus.PendingPayment
        });
    }

    [HttpGet]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Cancel(int orderId, CancellationToken ct)
    {
        if (orderId <= 0)
        {
            return NotFound();
        }

        var order = await _orderService.GetForCustomerAsync(CurrentUserId, orderId, ct);
        if (order is null)
        {
            return NotFound();
        }

        return View(order);
    }
}
