using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;

namespace SupermarketErp.Api.Features.Ecommerce;

[ApiController]
[Route("api/store/products")]
[AllowAnonymous]
public sealed class StorefrontCatalogController(IStorefrontCatalog catalog) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? search,
        [FromQuery] Guid? familyId,
        [FromQuery] bool? promo,
        [FromQuery] bool? inStock,
        [FromQuery] string? ids,
        [FromQuery] string? sort,
        [FromQuery] int? page,
        [FromQuery] int? size,
        CancellationToken ct)
    {
        // Products sold online. search matches name or SKU, familyId keeps one department, promo keeps discounted
        // products, inStock those that can be ordered, ids (up to 100, comma separated) a chosen set such as the
        // customer's favourites. sort: FEATURED (in stock first, then by name; the default), DISCOUNT, PRICE_ASC,
        // PRICE_DESC or NAME ("price-asc" is read as PRICE_ASC). Counts: all, inStock, promo.
        if (search is { Length: > 120 }) throw new DomainValidationException("search cannot exceed 120 characters");
        var paging = PageParams.Of(page, size);
        var order = TextSearch.Filter("sort", sort?.Replace('-', '_'), Sorts);
        var chosen = ParseIds(ids);
        var matching = Featured(await catalog.List(search, familyId, ct)).ToArray();
        IEnumerable<StorefrontProductView> rows = matching
            .Where(p => promo != true || Promoted(p))
            .Where(p => inStock != true || p.InStock)
            .Where(p => chosen.Count == 0 || chosen.Contains(p.Id));
        rows = order switch
        {
            "DISCOUNT" => rows.OrderByDescending(p => p.DiscountPercent),
            "PRICE_ASC" => rows.OrderBy(Price),
            "PRICE_DESC" => rows.OrderByDescending(Price),
            "NAME" => rows.OrderBy(p => TextSearch.SortKey(p.Name), StringComparer.Ordinal).ThenBy(p => p.Id.ToString(), StringComparer.Ordinal),
            _ => rows,
        };
        var list = rows.ToArray();
        if (paging is null) return Ok(list);
        var all = await catalog.List(null, null, ct);
        return Ok(Paging.Slice(list, paging, new Dictionary<string, long>
        {
            ["all"] = all.Count,
            ["inStock"] = all.LongCount(p => p.InStock),
            ["promo"] = all.LongCount(Promoted),
        }));
    }

    private const int MaxIds = 100;
    private static readonly IReadOnlySet<string> Sorts =
        new HashSet<string> { "FEATURED", "DISCOUNT", "PRICE_ASC", "PRICE_DESC", "NAME" };

    private static IEnumerable<StorefrontProductView> Featured(IEnumerable<StorefrontProductView> products) =>
        products.OrderBy(p => !p.InStock)
            .ThenBy(p => TextSearch.SortKey(p.Name), StringComparer.Ordinal)
            .ThenBy(p => p.Id.ToString(), StringComparer.Ordinal);

    private static bool Promoted(StorefrontProductView product) => product.RegularPrice is not null && product.DiscountPercent > 0;

    /// <summary>The price as a number ("1.250 TND" is 1.250).</summary>
    private static decimal Price(StorefrontProductView product) =>
        decimal.Parse(product.UnitPrice.Replace(" TND", string.Empty, StringComparison.Ordinal).Trim(),
            System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture);

    private static HashSet<Guid> ParseIds(string? ids)
    {
        var result = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(ids)) return result;
        foreach (var part in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(part, out var id)) throw new DomainValidationException("Invalid value for 'ids'");
            result.Add(id);
        }
        if (result.Count > MaxIds) throw new DomainValidationException($"ids cannot list more than {MaxIds} products");
        return result;
    }

    [HttpGet("{productId:guid}")]
    public async Task<ActionResult<StorefrontProductView>> Get(
        Guid productId,
        CancellationToken ct)
    {
        var product = await catalog.Get(productId, ct);
        return product is null ? NotFound() : Ok(product);
    }
}
