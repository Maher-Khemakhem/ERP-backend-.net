namespace SupermarketErp.Api.Features.Procurement;

public sealed class PurchaseOrderLookup(IProcurementRepository repository) : IPurchaseOrderLookup
{
    public Task<bool> SupplierExists(Guid supplierId, CancellationToken ct) =>
        supplierId == Guid.Empty ? Task.FromResult(false) : repository.SupplierExists(supplierId, ct);

    public async Task<PurchaseOrderInfo?> FindOrder(Guid orderId, CancellationToken ct) =>
        orderId == Guid.Empty || await repository.FindOrder(orderId, ct) is not { } order
            ? null
            : new PurchaseOrderInfo(order.Id, order.SupplierId, order.Status, order.TotalCost);
}
