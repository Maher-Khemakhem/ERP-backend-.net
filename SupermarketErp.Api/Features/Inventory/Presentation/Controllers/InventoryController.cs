using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;

namespace SupermarketErp.Api.Features.Inventory;

[ApiController]
[Route("api/inventory")]
public sealed class InventoryController(IInventoryService service) : ControllerBase
{
    [HttpGet("stock")]
    [Authorize(Policy = Policies.StaffRead)]
    public async Task<IActionResult> ListStock(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] Guid? familyId,
        [FromQuery] string? status,
        CancellationToken ct)
    {
        // Sorted by name. status: IN_STOCK, LOW_STOCK, OUT_OF_STOCK or EXPIRING_SOON (a lot expires within 7 days,
        // or already has). Counts: all, inStock, lowStock, outOfStock, expiringSoon, perishable.
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var statusFilter = TextSearch.Filter("status", status, StockFilters);
        var soon = DateOnly.FromDateTime(DateTime.Today).AddDays(7);
        var all = (await service.ListStock(ct))
            .OrderBy(s => TextSearch.SortKey(s.Name), StringComparer.Ordinal)
            .ThenBy(s => TextSearch.SortKey(s.Sku), StringComparer.Ordinal)
            .ToArray();
        bool ExpiringSoon(StockSummaryView s) =>
            s.EarliestExpiryDate is not null && DateOnly.Parse(s.EarliestExpiryDate, System.Globalization.CultureInfo.InvariantCulture) <= soon;
        var rows = all
            .Where(s => familyId is null || s.FamilyId == familyId)
            .Where(s => statusFilter is null || (statusFilter == "EXPIRING_SOON" ? ExpiringSoon(s) : s.Status == statusFilter))
            .Where(s => TextSearch.Matches(needle, s.Name, s.Sku, s.FamilyName))
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () => new Dictionary<string, long>
        {
            ["all"] = all.Length,
            ["inStock"] = all.LongCount(s => s.Status == "IN_STOCK"),
            ["lowStock"] = all.LongCount(s => s.Status == "LOW_STOCK"),
            ["outOfStock"] = all.LongCount(s => s.Status == "OUT_OF_STOCK"),
            ["expiringSoon"] = all.LongCount(ExpiringSoon),
            ["perishable"] = all.LongCount(s => s.Perishable),
        }));
    }

    private static readonly IReadOnlySet<string> StockFilters =
        new HashSet<string> { "IN_STOCK", "LOW_STOCK", "OUT_OF_STOCK", "EXPIRING_SOON" };

    [HttpGet("stock/{productId:guid}")]
    [Authorize(Policy = Policies.StaffRead)]
    public async Task<ActionResult<StockLevelView>> GetStock(
        Guid productId,
        CancellationToken ct)
    {
        var stock = await service.GetStock(productId, ct);
        return stock is null ? NotFound() : Ok(stock);
    }

    [HttpPost("receive-stock")]
    [Authorize(Policy = Policies.InventoryWrite)]
    public async Task<ActionResult<ReceiveStockResponse>> ReceiveStock(
        [FromBody] ReceiveStockRequest request,
        CancellationToken ct)
    {
        await service.ReceiveStock(request, ct);
        return Ok(new ReceiveStockResponse("received"));
    }

    /// <summary>Removes expired, damaged or lost goods from one lot; Finance books their cost as shrinkage.</summary>
    [HttpPost("write-off")]
    [Authorize(Policy = Policies.InventoryWrite)]
    public async Task<ActionResult<WriteOffResponse>> WriteOff(
        [FromBody] WriteOffRequest request,
        CancellationToken ct)
    {
        var cost = await service.WriteOff(request, ct);
        return Ok(new WriteOffResponse("written-off",
            $"{cost.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} TND"));
    }

    [HttpGet("product-families")]
    [Authorize(Roles = Roles.Admin + "," + Roles.Manager + "," + Roles.InventoryManager)]
    public async Task<IActionResult> ListFamilies(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        CancellationToken ct)
    {
        // Families sorted by name; q searches the name.
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var rows = (await service.ListFamilies(ct))
            .Where(family => TextSearch.Matches(needle, family.Name))
            .OrderBy(family => TextSearch.SortKey(family.Name), StringComparer.Ordinal)
            .ToArray();
        return Ok(Paging.Respond(rows, paging));
    }

    [HttpPost("product-families")]
    [Authorize(Policy = Policies.InventoryWrite)]
    public async Task<IActionResult> CreateFamily(
        [FromBody] CreateFamilyRequest request,
        CancellationToken ct) =>
        Ok(new { familyId = await service.CreateFamily(request, ct) });
}
