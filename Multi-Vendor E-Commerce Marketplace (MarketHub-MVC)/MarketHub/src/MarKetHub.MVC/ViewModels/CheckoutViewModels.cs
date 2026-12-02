using System.ComponentModel.DataAnnotations;
using MarketHub.BLL.Models;

namespace MarketHub.MVC.ViewModels;

public sealed class CheckoutViewModel
{
    [Required(ErrorMessage = "Please enter the recipient's full name.")]
    [StringLength(100, ErrorMessage = "Full name must not exceed 100 characters.")]
    [Display(Name = "Full name")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter a phone number.")]
    [StringLength(30, ErrorMessage = "Phone number must not exceed 30 characters.")]
    [Phone(ErrorMessage = "Please enter a valid phone number.")]
    [Display(Name = "Phone number")]
    public string Phone { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter your street address.")]
    [StringLength(250, ErrorMessage = "Street address must not exceed 250 characters.")]
    [Display(Name = "Street address")]
    public string Address { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter your city.")]
    [StringLength(80, ErrorMessage = "City must not exceed 80 characters.")]
    [Display(Name = "City")]
    public string City { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter your country.")]
    [StringLength(80, ErrorMessage = "Country must not exceed 80 characters.")]
    [Display(Name = "Country")]
    public string Country { get; set; } = string.Empty;

    public CartDto Cart { get; set; } = new();
}