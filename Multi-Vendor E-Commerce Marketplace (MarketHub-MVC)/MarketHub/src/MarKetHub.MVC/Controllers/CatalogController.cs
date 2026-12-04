using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MarketHub.MVC.Controllers
{
    [AllowAnonymous]
    [Route("Products")]
    public class CatalogController : Controller
    {
        private readonly ICatalogService _catalogService;
        private readonly IReviewService _reviewService;

        public CatalogController(ICatalogService catalogService, IReviewService reviewService)
        {
            _catalogService = catalogService;
            _reviewService = reviewService;
        }

        [HttpGet("")]
        public async Task<IActionResult> Index([FromQuery] ProductQuery query)
        {
            var result = await _catalogService.SearchAsync(query);
            ViewBag.Categories = await _catalogService.GetActiveCategoriesAsync();

            return View(result);
        }

        [HttpGet("Details/{id:int}")]
        public async Task<IActionResult> Details(int id)
        {
            var product = await _catalogService.GetDetailsAsync(id);

            if (product == null)
                return NotFound();

            // TASK-31: the review form is shown only to a customer who received this product and did not review it yet.
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            ViewBag.CanReview = userId is not null
                && await _reviewService.CanReviewAsync(userId, id);

            return View(product);
        }
    }
}