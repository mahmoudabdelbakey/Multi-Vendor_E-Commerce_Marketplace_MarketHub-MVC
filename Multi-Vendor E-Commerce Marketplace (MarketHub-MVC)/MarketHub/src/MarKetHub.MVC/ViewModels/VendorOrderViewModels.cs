using MarKetHub.DAL.Enums;
using MarketHub.BLL.Common;
using MarketHub.BLL.Models;

namespace MarketHub.MVC.ViewModels;

public class VendorOrdersViewModel
{
    public PagedResult<VendorOrderItemDto> Result { get; init; } = new();
    public FulfillmentStatus? Status { get; init; }
}
