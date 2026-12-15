using MarketHub.BLL.Common;
using MarketHub.BLL.Models;

namespace MarketHub.MVC.ViewModels;

public class AdminProductsViewModel
{
    public PagedResult<AdminProductDto> Result { get; init; } = new();
    public string? Search { get; init; }
}
