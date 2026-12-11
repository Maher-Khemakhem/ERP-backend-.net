using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;

namespace SupermarketErp.Api.Features.Ecommerce;

[ApiController]
[Route("api/store")]
[Authorize(Roles = Roles.Customer)]
public sealed class StorefrontOrderController(IStorefrontOrderService service) : ControllerBase
{
    [HttpGet("cart")]
    public async Task<ActionResult<CartView>> GetCart(CancellationToken ct) =>
        Ok(await service.GetCart(CustomerId(), ct));

    [HttpPost("cart/items")]
    public async Task<ActionResult<CartView>> AddCartItem(
        [FromBody] QuantityRequest request,
        CancellationToken ct) =>
        Ok(await service.AddCartItem(CustomerId(), request, ct));

    [HttpPut("cart/items/{productId:guid}")]
    public async Task<ActionResult<CartView>> ChangeCartItem(
        Guid productId,
        [FromBody] QuantityRequest request,
        CancellationToken ct)
    {
        if (productId != request.ProductId)
            throw new DomainValidationException("Product ID in path and body must match.");
        return Ok(await service.ChangeCartItem(CustomerId(), request, ct));
    }

    [HttpDelete("cart/items/{productId:guid}")]
    public async Task<ActionResult<CartView>> RemoveCartItem(
        Guid productId,
        CancellationToken ct) =>
        Ok(await service.RemoveCartItem(CustomerId(), productId, ct));

    [HttpPost("checkout")]
    public async Task<ActionResult<OnlineOrderView>> Checkout(CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await service.Checkout(CustomerId(), ct));

    [HttpPost("checkout/{orderId:guid}/confirm-payment")]
    public async Task<ActionResult<OnlineOrderView>> ConfirmPayment(
        Guid orderId,
        CancellationToken ct) =>
        Ok(await service.ConfirmDemoPayment(CustomerId(), orderId, ct));

    [HttpGet("orders")]
    public async Task<IActionResult> ListOrders(
        [FromQuery] string? status,
        [FromQuery] int? page,
        [FromQuery] int? size,
        CancellationToken ct)
    {
        // Newest first. status is ACTIVE (awaiting payment, confirmed, preparing or ready) or DONE (every other
        // status). Counts: all, active, done, ready.
        var paging = PageParams.Of(page, size);
        var statusFilter = TextSearch.Filter("status", status, CustomerOrderFilters);
        var all = (await service.ListCustomerOrders(CustomerId(), ct))
            .OrderByDescending(o => o.CreatedAt, StringComparer.Ordinal)
            .ThenBy(o => o.Id.ToString(), StringComparer.Ordinal)
            .ToArray();
        var rows = all
            .Where(o => statusFilter is null || CustomerActive.Contains(o.Status) == (statusFilter == "ACTIVE"))
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () =>
        {
            long active = all.LongCount(o => CustomerActive.Contains(o.Status));
            return new Dictionary<string, long>
            {
                ["all"] = all.Length, ["active"] = active, ["done"] = all.Length - active,
                ["ready"] = all.LongCount(o => o.Status == "READY"),
            };
        }));
    }

    private static readonly IReadOnlySet<string> CustomerActive =
        new HashSet<string> { "PENDING_PAYMENT", "CONFIRMED", "PREPARING", "READY" };
    private static readonly IReadOnlySet<string> CustomerOrderFilters = new HashSet<string> { "ACTIVE", "DONE" };

    [HttpGet("orders/{orderId:guid}")]
    public async Task<ActionResult<OnlineOrderView>> GetOrder(
        Guid orderId,
        CancellationToken ct) =>
        Ok(await service.GetCustomerOrder(CustomerId(), orderId, ct));

    [HttpPost("orders/{orderId:guid}/cancel")]
    public async Task<ActionResult<OnlineOrderView>> CancelOrder(
        Guid orderId,
        CancellationToken ct) =>
        Ok(await service.CancelOrder(CustomerId(), orderId, ct));

    private Guid CustomerId() =>
        Guid.TryParse(User.FindFirstValue("userId"), out var id)
            ? id
            : throw new ConflictException("The authenticated token has no user ID.");
}
