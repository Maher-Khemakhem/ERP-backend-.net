using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;

namespace SupermarketErp.Api.Features.Finance;

/// <summary>
/// Where each purchase order stands in Finance (to invoice, invoiced, paid). Inventory managers may read it so the
/// Procurement screen can show it; the rest of the books stay limited to admins, managers and accountants.
/// </summary>
[ApiController]
[Route("api/finance/purchase-order-billing")]
[Authorize(Roles = Roles.Admin + "," + Roles.Manager + "," + Roles.Accountant + "," + Roles.InventoryManager)]
public sealed class OrderBillingController(IFinanceService service) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<OrderBillingView>>> List(CancellationToken ct) =>
        Ok(await service.ListOrderBilling(ct));
}
