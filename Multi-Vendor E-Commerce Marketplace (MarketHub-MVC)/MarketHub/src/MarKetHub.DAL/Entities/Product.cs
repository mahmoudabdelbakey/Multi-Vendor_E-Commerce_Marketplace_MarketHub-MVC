namespace MarketHub.DAL.Entities;

public class Product
{
    public int Id { get; set; }

    /// <summary>The owner. This column is the basis of Vendor isolation.</summary>
    public int VendorProfileId { get; set; }
    public VendorProfile Vendor { get; set; } = null!;

    public int CategoryId { get; set; }
    public Category Category { get; set; } = null!;

    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int StockQuantity { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// TASK-62. Filled only when the Super Admin hides the product for breaking the rules. While it has a value
    /// the vendor cannot make the product visible again; the admin restores it (which clears the reason).
    /// </summary>
    public string? ModerationReason { get; set; }

    /// <summary>TASK-62. When the product was hidden by the admin.</summary>
    public DateTime? ModeratedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    public ICollection<ProductImage> Images { get; set; } = new List<ProductImage>();
}
