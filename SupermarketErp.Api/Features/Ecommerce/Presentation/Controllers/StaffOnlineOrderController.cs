using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;

namespace SupermarketErp.Api.Features.Ecommerce;

[ApiController]
[Route("api/online-orders")]
[Authorize(Roles = Roles.Admin + "," + Roles.Manager + "," + Roles.Cashier)]
public sealed class StaffOnlineOrderController(IStorefrontOrderService service) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] string? status,
        CancellationToken ct)
    {
        // Newest first. status is ACTIVE (confirmed, preparing or ready) or one order status; q searches the order
        // number, customer id, username and name. Counts: all, active, and one per status (pendingPayment, ...).
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var statusFilter = TextSearch.Filter("status", status, StatusFilters);
        var all = (await service.ListStaffOrders(ct))
            .OrderByDescending(o => o.CreatedAt, StringComparer.Ordinal)
            .ThenBy(o => o.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        var rows = all
            .Where(o => statusFilter is null || (statusFilter == "ACTIVE" ? ActiveStatuses.Contains(o.Status) : o.Status == statusFilter))
            .Where(o => TextSearch.Matches(needle, o.OrderNumber, o.CustomerId.ToString(), o.CustomerUsername, o.CustomerName))
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () =>
        {
            var counts = new Dictionary<string, long>
            {
                ["all"] = all.Length,
                ["active"] = all.LongCount(o => ActiveStatuses.Contains(o.Status)),
            };
            foreach (var value in OrderStatuses)
                counts[CountKey(value)] = all.LongCount(o => o.Status == value);
            return counts;
        }));
    }

    private static readonly string[] OrderStatuses =
        ["PENDING_PAYMENT", "EXPIRED", "CONFIRMED", "PREPARING", "READY", "COMPLETED", "CANCELLED"];
    private static readonly IReadOnlySet<string> ActiveStatuses = new HashSet<string> { "CONFIRMED", "PREPARING", "READY" };
    private static readonly IReadOnlySet<string> StatusFilters = new HashSet<string>(OrderStatuses) { "ACTIVE" };

    /// <summary>PENDING_PAYMENT becomes pendingPayment.</summary>
    private static string CountKey(string status)
    {
        var words = status.ToLowerInvariant().Split('_');
        return words[0] + string.Concat(words.Skip(1).Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    }

    [HttpGet("{orderId:guid}")]
    public async Task<ActionResult<StaffOnlineOrderView>> Get(
        Guid orderId,
        CancellationToken ct) =>
        Ok(await service.GetStaffOrder(orderId, ct));

    [HttpPatch("{orderId:guid}/status")]
    public async Task<ActionResult<StaffOnlineOrderView>> AdvanceStatus(
        Guid orderId,
        [FromBody] FulfillmentStatusRequest request,
        CancellationToken ct) =>
        Ok(await service.AdvanceStatus(orderId, request.Status, ct));

    [HttpPost("{orderId:guid}/pickup")]
    public async Task<ActionResult<StaffOnlineOrderView>> CompletePickup(
        Guid orderId,
        [FromBody] PickupRequest request,
        CancellationToken ct) =>
        Ok(await service.CompletePickup(
            orderId,
            request.Code,
            User.FindFirstValue("sub") ?? "staff",
            ct));

    [HttpPost("{orderId:guid}/cancel")]
    public async Task<ActionResult<StaffOnlineOrderView>> Cancel(
        Guid orderId,
        CancellationToken ct) =>
        Ok(await service.CancelStaffOrder(orderId, ct));
}
