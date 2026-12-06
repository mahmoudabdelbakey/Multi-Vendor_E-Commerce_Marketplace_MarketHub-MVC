using MarketHub.BLL.Interfaces;
using MarketHub.DAL.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MarketHub.MVC.Controllers;

// TASK-52: only customers write reviews (the service also checks that this customer bought the product).
[Authorize(Roles = Roles.Customer)]
[Route("Reviews")]
public class ReviewsController : Controller
{
    private readonly IReviewService _reviewService;

    public ReviewsController(IReviewService reviewService)
    {
        _reviewService = reviewService;
    }

    [HttpPost("Add")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(
        int productId,
        int rating,
        string? comment,
        CancellationToken ct)
    {
        var customerId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(customerId))
            return Challenge();

        var result = await _reviewService.AddAsync(
            customerId, productId, rating, comment, ct);

        var detailsUrl = Url.Action("Details", "Catalog", new { id = productId }) ?? "/Products";

        if (!result.Success)
        {
            TempData["Error"] = string.IsNullOrWhiteSpace(result.Message)
                ? "Could not submit your review. Please try again."
                : result.Message;

            return Redirect(detailsUrl);
        }

        TempData["Success"] = string.IsNullOrWhiteSpace(result.Message)
            ? "Your review has been submitted."
            : result.Message;

        return Redirect(detailsUrl);
    }
}