using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;
using SupermarketErp.Api.Features.Procurement;

namespace SupermarketErp.Api.Features.Finance;

[ApiController]
[Route("api/finance")]
[Authorize(Roles = Roles.Admin + "," + Roles.Manager + "," + Roles.Accountant)]
public sealed class FinanceController(IFinanceService service, IPurchaseOrderLookup purchaseOrders) : ControllerBase
{
    [HttpGet("ledger")]
    public async Task<ActionResult<IReadOnlyList<LedgerEntryView>>> ListLedger(
        CancellationToken ct) =>
        Ok(await service.ListLedger(ct));

    [HttpGet("journals")]
    public async Task<IActionResult> ListJournals(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] string? group,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken ct)
    {
        // Newest first. group is SALES, PURCHASES, CASH or OTHER; q searches the description, the event key and the
        // supplier of the invoice or purchase order the entry refers to; from and to keep entries posted on those UTC
        // days and between. Counts: all, sales, purchases, cash, other.
        var paging = PageParams.Of(page, size);
        if (from is not null && to is not null && to < from) throw new DomainValidationException("to cannot be before from");
        var fromText = from?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var toText = to?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var needle = TextSearch.Needle(q);
        var groupFilter = TextSearch.Filter("group", group, JournalGroups);
        var supplierOf = await SupplierByReference(ct);
        var all = (await service.ListJournals(ct))
            .Select(j => j with { SupplierName = j.ReferenceId is { } reference ? supplierOf.GetValueOrDefault(reference) : null })
            .OrderByDescending(j => j.PostedAt, StringComparer.Ordinal)
            .ThenBy(j => j.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        var rows = all
            .Where(j => groupFilter is null || groupFilter == JournalGroup(j.EventKey))
            .Where(j => fromText is null || string.CompareOrdinal(j.PostedAt[..10], fromText) >= 0)
            .Where(j => toText is null || string.CompareOrdinal(j.PostedAt[..10], toText) <= 0)
            .Where(j => TextSearch.Matches(needle, j.Description, j.EventKey, j.SupplierName))
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () =>
        {
            var byGroup = all.GroupBy(j => JournalGroup(j.EventKey)).ToDictionary(g => g.Key, g => g.LongCount());
            return new Dictionary<string, long>
            {
                ["all"] = all.Length,
                ["sales"] = byGroup.GetValueOrDefault("SALES"),
                ["purchases"] = byGroup.GetValueOrDefault("PURCHASES"),
                ["cash"] = byGroup.GetValueOrDefault("CASH"),
                ["other"] = byGroup.GetValueOrDefault("OTHER"),
            };
        }));
    }

    private static readonly IReadOnlySet<string> JournalGroups = new HashSet<string> { "SALES", "PURCHASES", "CASH", "OTHER" };

    /// <summary>
    /// The group of a journal entry, from the kind its event key starts with: SALES (till and online sales),
    /// PURCHASES (receipts, supplier invoices and payments), CASH (till open and close, card settlements) or OTHER.
    /// </summary>
    internal static string JournalGroup(string? eventKey) => (eventKey ?? string.Empty).Split(':', 2)[0] switch
    {
        "sale" or "online-sale" => "SALES",
        "goods-received" or "supplier-invoice" or "supplier-payment" => "PURCHASES",
        "cash-open" or "cash-close" or "card-settlement" => "CASH",
        _ => "OTHER",
    };

    /// <summary>Supplier name by the id an entry refers to: a supplier invoice or a purchase order.</summary>
    private async Task<Dictionary<Guid, string>> SupplierByReference(CancellationToken ct)
    {
        var names = await purchaseOrders.SupplierNames(ct);
        var result = new Dictionary<Guid, string>();
        foreach (var (orderId, supplierId) in await purchaseOrders.OrderSuppliers(ct))
            if (names.TryGetValue(supplierId, out var name)) result[orderId] = name;
        foreach (var invoice in await service.ListInvoices(ct))
            if (names.TryGetValue(invoice.SupplierId, out var name)) result[invoice.Id] = name;
        return result;
    }

    [HttpGet("reports/profit-and-loss")]
    public async Task<ActionResult<ProfitAndLossView>> ProfitAndLoss(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken ct) =>
        Ok(await service.ProfitAndLoss(from, to, ct));

    [HttpGet("supplier-invoices")]
    public async Task<IActionResult> ListInvoices(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] string? status,
        CancellationToken ct)
    {
        // Latest issue date first. status is TODO (open or partly paid), OPEN, PARTIALLY_PAID, PAID or CANCELLED;
        // q searches the invoice number and the supplier name. Counts: all, todo, paid, cancelled, overdue (due date
        // passed with money still owed). Totals: outstanding, what is still owed on invoices to pay.
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var statusFilter = TextSearch.Filter("status", status, InvoiceFilters);
        var all = (await service.ListInvoices(ct))
            .OrderByDescending(i => i.IssueDate, StringComparer.Ordinal)
            .ThenBy(i => i.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        var supplierNames = needle.Length == 0 ? new Dictionary<Guid, string>() : await purchaseOrders.SupplierNames(ct);
        var rows = all
            .Where(i => statusFilter is null || (statusFilter == "TODO" ? IsToPay(i) : i.Status == statusFilter))
            .Where(i => TextSearch.Matches(needle, i.InvoiceNumber, supplierNames.GetValueOrDefault(i.SupplierId)))
            .ToArray();
        var today = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return Ok(Paging.Respond(rows, paging,
            () => new Dictionary<string, long>
            {
                ["all"] = all.Length,
                ["todo"] = all.LongCount(IsToPay),
                ["paid"] = all.LongCount(i => i.Status == "PAID"),
                ["cancelled"] = all.LongCount(i => i.Status == "CANCELLED"),
                ["overdue"] = all.LongCount(i => IsToPay(i) && i.DueDate is not null
                    && string.CompareOrdinal(i.DueDate, today) < 0 && MoneyValue(i.Outstanding) > 0),
            },
            () => new Dictionary<string, string>
            {
                ["outstanding"] = MoneyText(all.Where(IsToPay).Sum(i => MoneyValue(i.Outstanding))),
            }));
    }

    private static readonly IReadOnlySet<string> InvoiceFilters =
        new HashSet<string> { "TODO", "OPEN", "PARTIALLY_PAID", "PAID", "CANCELLED" };

    private static bool IsToPay(InvoiceView invoice) => invoice.Status is "OPEN" or "PARTIALLY_PAID";

    /// <summary>Reads a money string of the API ("12.500 TND").</summary>
    private static decimal MoneyValue(string value) =>
        decimal.Parse(value.Replace(" TND", string.Empty, StringComparison.Ordinal), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture);

    private static string MoneyText(decimal value) =>
        $"{decimal.Round(value, 3, MidpointRounding.AwayFromZero).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} TND";

    [HttpPost("supplier-invoices")]
    public async Task<ActionResult<InvoiceView>> CreateInvoice(
        [FromBody] CreateInvoiceRequest request,
        CancellationToken ct) =>
        Ok(await service.CreateInvoice(request, ct));

    [HttpPost("supplier-invoices/{invoiceId:guid}/payments")]
    public async Task<ActionResult<InvoiceView>> PayInvoice(
        Guid invoiceId,
        [FromBody] PayInvoiceRequest request,
        CancellationToken ct)
    {
        var invoice = await service.PayInvoice(invoiceId, request, ct);
        return invoice is null
            ? throw new DomainValidationException($"Supplier invoice not found: {invoiceId}")
            : Ok(invoice);
    }

    [HttpPost("settlements/card")]
    public async Task<IActionResult> SettleCard(
        [FromBody] CardSettlementRequest request,
        CancellationToken ct)
    {
        await service.SettleCard(request, ct);
        return Ok();
    }
}
