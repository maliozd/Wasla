namespace Wasla.Web.Models.Orders;

/// <summary>A product's name with the customer's note behind it (<c>_OrderItemTitle.cshtml</c>).</summary>
/// <param name="CssClass">The place's own class for a product's name: it sets the size.</param>
public sealed record OrderItemTitleModel(string Name, string? Note, string CssClass);
