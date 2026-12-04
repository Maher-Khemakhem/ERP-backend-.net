namespace SupermarketErp.Api.Features.Procurement;

public static class PurchaseOrderStatus
{
    public const string Draft = "DRAFT";
    public const string Placed = "PLACED";
    public const string Received = "RECEIVED";
    public const string Cancelled = "CANCELLED";
}

/// <summary>Where the e-mail sending a placed purchase order to its supplier stands.</summary>
public static class SupplierEmailState
{
    public const string Pending = "PENDING";
    public const string Sent = "SENT";
    public const string NotSent = "NOT_SENT";
}

public sealed class SupplierEntity
{
    private SupplierEntity() { } // EF Core

    public Guid Id { get; private set; }
    public string Name { get; private set; } = "";
    public string? ContactEmail { get; private set; }
    public string? ContactPhone { get; private set; }
    public string? Address { get; private set; }

    public static SupplierEntity Create(string? name, string? contactEmail, string? phone, string? address)
    {
        var supplier = new SupplierEntity { Id = Guid.NewGuid() };
        supplier.Update(name, contactEmail, phone, address);
        return supplier;
    }

    public void Update(string? name, string? contactEmail, string? phone, string? address)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainValidationException("Supplier name is required.");
        if (name.Trim().Length > 255) throw new DomainValidationException("Supplier name is too long.");
        if (address?.Length > 500) throw new DomainValidationException("Address cannot exceed 500 characters.");
        Name = name.Trim();
        ContactEmail = contactEmail;
        ContactPhone = phone;
        Address = address;
    }
}

/// <summary>What the warehouse reports for one order line when goods arrive.</summary>
public sealed record ReceivedLine(Guid PurchaseOrderLineId, decimal Quantity, string UnitType);

/// <summary>An order to a supplier: draft -> placed -> received, or cancelled while it is draft or placed.</summary>
public sealed class PurchaseOrderEntity
{
    private PurchaseOrderEntity() { } // EF Core

    public Guid Id { get; private set; }
    public Guid SupplierId { get; private set; }
    public string Status { get; private set; } = PurchaseOrderStatus.Draft;
    public DateTimeOffset PlacedAt { get; private set; }
    public List<PurchaseOrderLineEntity> Lines { get; private set; } = [];

    /// <summary>When the order was last asked to be e-mailed to the supplier (placing it, or a re-send). Null: never.</summary>
    public DateTimeOffset? SupplierEmailRequestedAt { get; private set; }
    /// <summary>When the last request was handed to the mail server.</summary>
    public DateTimeOffset? SupplierEmailedAt { get; private set; }
    public string? SupplierEmailTo { get; private set; }
    /// <summary>Why the last request was not sent; null when it was sent or is still pending.</summary>
    public string? SupplierEmailError { get; private set; }

    /// <summary>Where the e-mail to the supplier stands, or null when it was never requested (draft orders).</summary>
    public string? SupplierEmailStatus =>
        SupplierEmailRequestedAt is null ? null
        : SupplierEmailError is not null ? SupplierEmailState.NotSent
        : SupplierEmailedAt >= SupplierEmailRequestedAt ? SupplierEmailState.Sent
        : SupplierEmailState.Pending;

    /// <summary>Quantity × unit cost of every line, rounded to the millime (TND has three decimals). Finance books
    /// this amount at receipt and clears exactly the same amount when the supplier invoice arrives.</summary>
    public decimal TotalCost => decimal.Round(Lines.Sum(x => x.Quantity * x.UnitCost), 3, MidpointRounding.AwayFromZero);

    public static PurchaseOrderEntity Draft(Guid supplierId, DateTimeOffset now) =>
        new() { Id = Guid.NewGuid(), SupplierId = supplierId, Status = PurchaseOrderStatus.Draft, PlacedAt = now };

    public void AddLine(Guid productId, decimal quantity, string unitType, decimal unitCost)
    {
        PurchaseOrderLineEntity.ValidateQuantity(quantity, unitType);
        if (unitCost < 0) throw new DomainValidationException("Unit cost cannot be negative.");
        Lines.Add(PurchaseOrderLineEntity.Create(Id, productId, quantity, unitType, unitCost));
    }

    /// <summary>Places the order and asks for it to be e-mailed to the supplier; returns the request time.</summary>
    public DateTimeOffset Place(DateTimeOffset now)
    {
        if (Status != PurchaseOrderStatus.Draft)
            throw new ConflictException($"Purchase order {Id}: expected DRAFT, current status {Status}");
        if (Lines.Count == 0) throw new ConflictException("Impossible d'envoyer une commande sans lignes");
        Status = PurchaseOrderStatus.Placed;
        return RequestSupplierEmail(now);
    }

    /// <summary>Asks for the order to be e-mailed to the supplier again (e.g. after fixing the supplier's address).</summary>
    public DateTimeOffset ResendToSupplier(DateTimeOffset now)
    {
        if (Status != PurchaseOrderStatus.Placed)
            throw new ConflictException("Seule une commande passée (en attente de livraison) peut être renvoyée au fournisseur.");
        if (SupplierEmailStatus == SupplierEmailState.Pending)
            throw new ConflictException("L'envoi de cette commande au fournisseur est déjà en cours.");
        return RequestSupplierEmail(now);
    }

    /// <summary>
    /// True when the e-mail request made at <paramref name="requestedAt"/> still has to be sent: it is the latest
    /// request and it has not been sent or refused yet. A retried or superseded event therefore sends nothing.
    /// </summary>
    public bool AwaitsSupplierEmail(DateTimeOffset requestedAt) =>
        SupplierEmailRequestedAt == requestedAt && SupplierEmailStatus == SupplierEmailState.Pending;

    public void RecordSupplierEmailSent(string to, DateTimeOffset at)
    {
        SupplierEmailedAt = at;
        SupplierEmailTo = to;
        SupplierEmailError = null;
    }

    public void RecordSupplierEmailNotSent(string? to, string reason)
    {
        SupplierEmailTo = to;
        SupplierEmailError = reason.Length > 500 ? reason[..500] : reason;
    }

    private DateTimeOffset RequestSupplierEmail(DateTimeOffset now)
    {
        // Millisecond precision: the time travels through the outbox as JSON and must compare equal afterwards.
        var requestedAt = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        SupplierEmailRequestedAt = requestedAt;
        SupplierEmailError = null;
        return requestedAt;
    }

    public void Cancel()
    {
        if (Status is not (PurchaseOrderStatus.Draft or PurchaseOrderStatus.Placed))
            throw new ConflictException($"Commande {Id} : seule une commande DRAFT ou PLACED peut être annulée");
        Status = PurchaseOrderStatus.Cancelled;
    }

    /// <summary>A receipt names every line of the order exactly once.</summary>
    public static void RequireWellFormedReceipt(IReadOnlyList<ReceivedLine>? received)
    {
        if (received is null || received.Count == 0 || received.Select(x => x.PurchaseOrderLineId).Distinct().Count() != received.Count)
            throw new DomainValidationException("A receipt must contain every order line exactly once.");
    }

    /// <summary>
    /// Checks a receipt against the order and returns the order line for each received line, in the same order.
    /// The order must be placed, every line must be received exactly as ordered (quantity and unit).
    /// </summary>
    public IReadOnlyList<PurchaseOrderLineEntity> MatchReceipt(IReadOnlyList<ReceivedLine> received)
    {
        if (Status != PurchaseOrderStatus.Placed) throw new ConflictException("Only a placed purchase order can be received.");
        if (Lines.Count != received.Count || received.Any(x => Lines.All(l => l.Id != x.PurchaseOrderLineId)))
            throw new DomainValidationException("A receipt must include every order line exactly once.");

        var matched = new List<PurchaseOrderLineEntity>();
        foreach (var receipt in received)
        {
            PurchaseOrderLineEntity.ValidateQuantity(receipt.Quantity, receipt.UnitType);
            var line = Lines.Single(x => x.Id == receipt.PurchaseOrderLineId);
            if (line.UnitType != PurchaseOrderLineEntity.UnitCode(receipt.UnitType) || line.Quantity != receipt.Quantity)
                throw new DomainValidationException("Received quantity and unit must match the purchase order.");
            matched.Add(line);
        }
        return matched;
    }

    public void MarkReceived() => Status = PurchaseOrderStatus.Received;
}

public sealed class PurchaseOrderLineEntity
{
    private PurchaseOrderLineEntity() { } // EF Core

    public Guid Id { get; private set; }
    public Guid PurchaseOrderId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public short UnitType { get; private set; }
    public decimal UnitCost { get; private set; }

    public string UnitName => UnitType == 0 ? "EACH" : "WEIGHT";

    internal static PurchaseOrderLineEntity Create(Guid orderId, Guid productId, decimal quantity, string unitType, decimal unitCost) =>
        new()
        {
            Id = Guid.NewGuid(), PurchaseOrderId = orderId, ProductId = productId, Quantity = quantity,
            UnitType = UnitCode(unitType), UnitCost = unitCost
        };

    public static short UnitCode(string unitType) =>
        unitType.Equals("EACH", StringComparison.OrdinalIgnoreCase) ? (short)0 : (short)1;

    public static void ValidateQuantity(decimal value, string unitType)
    {
        if (value <= 0) throw new DomainValidationException("Quantity must be positive.");
        if (unitType is not ("EACH" or "each" or "WEIGHT" or "weight")) throw new DomainValidationException("Unit type must be EACH or WEIGHT.");
        var each = unitType.Equals("EACH", StringComparison.OrdinalIgnoreCase);
        if (each && value != decimal.Truncate(value)) throw new DomainValidationException("EACH quantity must be a whole number.");
        if (!each && decimal.Round(value, 3) != value) throw new DomainValidationException("WEIGHT quantities support at most three decimal places.");
    }
}

public sealed class LowStockAlertEntity
{
    private LowStockAlertEntity() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ProductId { get; private set; }
    public DateTimeOffset RaisedAt { get; private set; }
    public bool Acknowledged { get; private set; }

    public static LowStockAlertEntity Raise(Guid productId, DateTimeOffset now) =>
        new() { Id = Guid.NewGuid(), ProductId = productId, RaisedAt = now, Acknowledged = false };

    public void Acknowledge() => Acknowledged = true;
}
