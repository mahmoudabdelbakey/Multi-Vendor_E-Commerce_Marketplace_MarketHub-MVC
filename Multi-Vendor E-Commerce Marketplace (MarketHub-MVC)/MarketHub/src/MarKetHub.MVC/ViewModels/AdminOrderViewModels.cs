using MarKetHub.DAL.Enums;
using MarketHub.BLL.Common;
using MarketHub.BLL.Models;

namespace MarketHub.MVC.ViewModels;

public class AdminOrdersViewModel
{
    public PagedResult<AdminOrderDto> Result { get; init; } = new();
    public OrderStatus? Status { get; init; }
}
