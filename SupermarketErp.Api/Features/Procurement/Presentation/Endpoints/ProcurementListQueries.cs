using System.Globalization;
using SupermarketErp.Api.Features.Inventory;

namespace SupermarketErp.Api.Features.Procurement;

/// <summary>
/// A supplier in the list, with its order history: <c>OrderCount</c> counts orders that are not cancelled,
/// <c>ReceivedTotal</c> adds up the cost of orders received into stock.
/// </summary>
public sealed record SupplierListView(Guid Id, string Name, string? ContactEmail, string? Phone, string? Address,
    long OrderCount, string ReceivedTotal);

/// <summary>Search, filters, sorting and paging of the procurement lists; the same rules as the Java controllers.</summary>
internal static class ProcurementListQueries
{
    private static readonly IReadOnlySet<string> OrderFilters =
        new HashSet<string> { "OPEN", "DRAFT", "PLACED", "RECEIVED", "CANCELLED" };
    private static readonly IReadOnlySet<string> AlertFilters = new HashSet<string> { "OPEN", "ACKNOWLEDGED" };

    /// <summary>Suppliers sorted by name; q searches the name, phone and e-mail.</summary>
    public static async Task<object> Suppliers(IProcurementService service, int? page, int? size, string? q, CancellationToken ct)
    {
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var ordersBySupplier = (await service.ListOrders(ct))
            .Where(order => order.Status != "CANCELLED")
            .GroupBy(order => order.SupplierId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var rows = (await service.ListSuppliers(ct))
            .Where(s => TextSearch.Matches(needle, s.Name, s.Phone, s.ContactEmail))
            .Select(s =>
            {
                var orders = ordersBySupplier.GetValueOrDefault(s.Id) ?? [];
                var received = orders.Where(order => order.Status == "RECEIVED").Sum(order => Amount(order.TotalCost));
                return new SupplierListView(s.Id, s.Name, s.ContactEmail, s.Phone, s.Address, orders.Length, Plain(received));
            })
            .OrderBy(s => TextSearch.SortKey(s.Name), StringComparer.Ordinal)
            .ThenBy(s => s.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        return Paging.Respond(rows, paging);
    }

    /// <summary>
    /// Purchase orders, newest first. status is OPEN (draft or placed), DRAFT, PLACED, RECEIVED or CANCELLED; q searches
    /// the supplier name, the order reference (first 8 characters of its id) and line product names.
    /// Counts: all, open, draft, placed, received, cancelled. Totals: toReceive, the value of placed orders.
    /// </summary>
    public static async Task<object> Orders(IProcurementService service, IInventoryStock inventory,
        int? page, int? size, string? q, string? status, CancellationToken ct)
    {
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var statusFilter = TextSearch.Filter("status", status, OrderFilters);
        var all = (await service.ListOrders(ct))
            .OrderByDescending(o => o.CreatedAt ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(o => o.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        var products = needle.Length == 0
            ? new Dictionary<Guid, ProductInfo>()
            : await inventory.FindProducts(all.SelectMany(o => o.Lines).Select(line => line.ProductId).Distinct().ToArray(), ct);
        var rows = all
            .Where(o => statusFilter is null || (statusFilter == "OPEN" ? IsOpen(o) : o.Status == statusFilter))
            .Where(o => TextSearch.Matches(needle, o.SupplierName, o.Id.ToString()[..8])
                || o.Lines.Any(line => products.TryGetValue(line.ProductId, out var product) && TextSearch.Matches(needle, product.Name)))
            .ToArray();
        return Paging.Respond(rows, paging,
            () => new Dictionary<string, long>
            {
                ["all"] = all.Length,
                ["open"] = all.LongCount(IsOpen),
                ["draft"] = all.LongCount(o => o.Status == "DRAFT"),
                ["placed"] = all.LongCount(o => o.Status == "PLACED"),
                ["received"] = all.LongCount(o => o.Status == "RECEIVED"),
                ["cancelled"] = all.LongCount(o => o.Status == "CANCELLED"),
            },
            () => new Dictionary<string, string>
            {
                ["toReceive"] = Plain(all.Where(o => o.Status == "PLACED").Sum(o => Amount(o.TotalCost))),
            });
    }

    /// <summary>Low-stock alerts, newest first. status is OPEN or ACKNOWLEDGED; q searches the product name.</summary>
    public static async Task<object> Alerts(IProcurementService service, int? page, int? size, string? q, string? status, CancellationToken ct)
    {
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var statusFilter = TextSearch.Filter("status", status, AlertFilters);
        var all = (await service.ListAlerts(ct))
            .OrderByDescending(alert => alert.CreatedAt, StringComparer.Ordinal)
            .ThenBy(alert => alert.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        var rows = all
            .Where(alert => statusFilter is null || alert.Acknowledged == (statusFilter == "ACKNOWLEDGED"))
            .Where(alert => TextSearch.Matches(needle, alert.ProductName))
            .ToArray();
        return Paging.Respond(rows, paging, () =>
        {
            long acknowledged = all.LongCount(alert => alert.Acknowledged);
            return new Dictionary<string, long> { ["all"] = all.Length, ["open"] = all.Length - acknowledged, ["acknowledged"] = acknowledged };
        });
    }

    private static bool IsOpen(OrderView order) => order.Status is "DRAFT" or "PLACED";

    private static decimal Amount(string value) => decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static string Plain(decimal value) =>
        decimal.Round(value, 3, MidpointRounding.AwayFromZero).ToString("0.000", CultureInfo.InvariantCulture);
}
