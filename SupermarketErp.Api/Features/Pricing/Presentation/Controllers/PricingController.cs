using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;
using SupermarketErp.Api.Features.Inventory;

namespace SupermarketErp.Api.Features.Pricing;

[ApiController]
[Route("api/pricing")]
public sealed class PricingController(IPricingManagementService service, IInventoryStock inventory) : ControllerBase
{
    [HttpGet("prices")]
    [Authorize(Policy = Policies.StaffRead)]
    [ProducesResponseType<IReadOnlyList<PriceView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPrices(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        CancellationToken ct)
    {
        // Prices sorted by product name; q searches the product name and SKU.
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var all = await service.ListPrices(ct);
        var products = await inventory.FindProducts(all.Select(price => price.ProductId).Distinct().ToArray(), ct);
        var rows = ByProduct(all.Where(price => MatchesProduct(needle, products.GetValueOrDefault(price.ProductId))), products, price => price.ProductId)
            .ToArray();
        return Ok(Paging.Respond(rows, paging));
    }

    private static bool MatchesProduct(string needle, ProductInfo? product) =>
        needle.Length == 0 || product is not null && TextSearch.Matches(needle, product.Name, product.Sku);

    /// <summary>Product name, then SKU, then product id; rows whose product is gone come first (empty name).</summary>
    private static IEnumerable<T> ByProduct<T>(IEnumerable<T> rows, IReadOnlyDictionary<Guid, ProductInfo> products, Func<T, Guid> productId) =>
        rows.OrderBy(row => TextSearch.SortKey(products.GetValueOrDefault(productId(row))?.Name), StringComparer.Ordinal)
            .ThenBy(row => TextSearch.SortKey(products.GetValueOrDefault(productId(row))?.Sku), StringComparer.Ordinal)
            .ThenBy(row => productId(row).ToString(), StringComparer.Ordinal);

    [HttpGet("prices/{productId:guid}")]
    [Authorize(Policy = Policies.StaffRead)]
    [ProducesResponseType<PriceView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PriceView>> GetPrice(Guid productId, CancellationToken ct)
    {
        var price = await service.GetPrice(productId, ct);
        return price is null ? NotFound() : Ok(price);
    }

    [HttpPost("prices")]
    [Authorize(Policy = Policies.InventoryWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetPrice(
        [FromBody] SetPriceRequest request,
        CancellationToken ct)
    {
        await service.SetPrice(request, ct);
        return Ok(new { productId = request.ProductId });
    }

    [HttpDelete("prices/{productId:guid}")]
    [Authorize(Policy = Policies.InventoryWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeletePrice(Guid productId, CancellationToken ct) =>
        await service.DeletePrice(productId, ct) ? Ok() : NotFound();

    [HttpGet("promotions")]
    [Authorize(Policy = Policies.StaffRead)]
    [ProducesResponseType<IReadOnlyList<PromotionView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPromotions(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] string? status,
        CancellationToken ct)
    {
        // The latest start first; q searches the product name and SKU, status is ACTIVE or INACTIVE.
        // Counts: all, active, inactive.
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var statusFilter = TextSearch.Filter("status", status, PromotionStatuses);
        var all = await service.ListPromotions(null, ct);
        var products = await inventory.FindProducts(all.Select(promotion => promotion.ProductId).Distinct().ToArray(), ct);
        var rows = all
            .Where(promotion => statusFilter is null || promotion.Active == (statusFilter == "ACTIVE"))
            .Where(promotion => MatchesProduct(needle, products.GetValueOrDefault(promotion.ProductId)))
            .OrderByDescending(promotion => promotion.ValidFrom)
            .ThenBy(promotion => promotion.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () =>
        {
            long active = all.LongCount(promotion => promotion.Active);
            return new Dictionary<string, long> { ["all"] = all.Count, ["active"] = active, ["inactive"] = all.Count - active };
        }));
    }

    private static readonly IReadOnlySet<string> PromotionStatuses = new HashSet<string> { "ACTIVE", "INACTIVE" };

    [HttpGet("promotions/{productId:guid}")]
    [Authorize(Policy = Policies.StaffRead)]
    [ProducesResponseType<IReadOnlyList<PromotionView>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PromotionView>>> ListPromotions(
        Guid productId,
        CancellationToken ct) =>
        Ok(await service.ListPromotions(productId, ct));

    [HttpPost("promotions")]
    [Authorize(Policy = Policies.InventoryWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> CreatePromotion(
        [FromBody] CreatePromotionRequest request,
        CancellationToken ct)
    {
        var promotionId = await service.CreatePromotion(request, ct);
        return Ok(new { promotionId });
    }

    [HttpDelete("promotions/{promotionId:guid}")]
    [Authorize(Policy = Policies.InventoryWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeactivatePromotion(
        Guid promotionId,
        CancellationToken ct) =>
        await service.DeactivatePromotion(promotionId, ct) ? Ok() : NotFound();
}
