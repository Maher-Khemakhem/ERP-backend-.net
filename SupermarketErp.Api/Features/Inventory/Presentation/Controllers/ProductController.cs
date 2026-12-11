using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;

namespace SupermarketErp.Api.Features.Inventory;

[ApiController]
[Route("api/inventory/products")]
public sealed class ProductController(IProductService service) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.StaffRead)]
    public async Task<IActionResult> List(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] Guid? familyId,
        CancellationToken ct)
    {
        // Catalog sorted by name; q searches name, SKU and family. Counts: all, perishable, weight.
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var all = (await service.List(ct))
            .OrderBy(p => TextSearch.SortKey(p.Name), StringComparer.Ordinal)
            .ThenBy(p => TextSearch.SortKey(p.Sku), StringComparer.Ordinal)
            .ToArray();
        var rows = all
            .Where(p => familyId is null || p.FamilyId == familyId)
            .Where(p => TextSearch.Matches(needle, p.Name, p.Sku, p.FamilyName))
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () => new Dictionary<string, long>
        {
            ["all"] = all.Length,
            ["perishable"] = all.LongCount(p => p.Perishable),
            ["weight"] = all.LongCount(p => p.UnitType == "WEIGHT"),
        }));
    }

    [HttpGet("{productId:guid}")]
    [Authorize(Policy = Policies.StaffRead)]
    public async Task<ActionResult<ProductView>> Get(Guid productId, CancellationToken ct)
    {
        var product = await service.Get(productId, ct);
        return product is null ? NotFound() : Ok(product);
    }

    [HttpPost]
    [Authorize(Policy = Policies.InventoryWrite)]
    public async Task<IActionResult> Create(
        [FromBody] CreateProductRequest request,
        CancellationToken ct) =>
        Ok(new { productId = await service.Create(request, ct) });

    [HttpDelete("{productId:guid}")]
    [Authorize(Policy = Policies.InventoryWrite)]
    public async Task<IActionResult> Delete(Guid productId, CancellationToken ct) =>
        // A product that ever had stock is refused as a conflict (409): its lots and sales would be orphaned.
        await service.Delete(productId, ct) ? NoContent() : NotFound();
}
