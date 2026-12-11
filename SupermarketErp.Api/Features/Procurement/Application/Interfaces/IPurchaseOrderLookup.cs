namespace SupermarketErp.Api.Features.Procurement;

/// <summary>A purchase order as other modules may see it: who it is for, where it stands, what was received.</summary>
/// <param name="ReceivedValue">Quantity × unit cost of every line, rounded to the millime: the amount Finance booked
/// to "goods received not invoiced" when the goods arrived. Only meaningful once <paramref name="Status"/> is RECEIVED.</param>
public sealed record PurchaseOrderInfo(Guid Id, Guid SupplierId, string Status, decimal ReceivedValue)
{
    public bool IsReceived => Status == PurchaseOrderStatus.Received;
}

/// <summary>
/// The Procurement module's read-only contract for other modules (Finance matches supplier invoices to receipts).
/// Suppliers and purchase orders belong to Procurement: other modules never read those tables themselves.
/// </summary>
public interface IPurchaseOrderLookup
{
    Task<bool> SupplierExists(Guid supplierId, CancellationToken ct);

    /// <summary>Supplier names by supplier id, for showing and searching supplier names next to invoices and journals.</summary>
    Task<IReadOnlyDictionary<Guid, string>> SupplierNames(CancellationToken ct);
    /// <summary>The supplier of every purchase order, by order id.</summary>
    Task<IReadOnlyDictionary<Guid, Guid>> OrderSuppliers(CancellationToken ct);
    /// <summary>The order, or null when it does not exist.</summary>
    Task<PurchaseOrderInfo?> FindOrder(Guid orderId, CancellationToken ct);
}
