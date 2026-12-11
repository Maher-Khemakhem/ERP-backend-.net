namespace SupermarketErp.Api.Features.Finance;

/// <summary>The chart of accounts used by the automatic postings.</summary>
public static class AccountCodes
{
    public const string CashOnHand = "CASH_ON_HAND";
    public const string Bank = "BANK";
    public const string CardClearing = "CARD_CLEARING";
    public const string SalesRevenue = "SALES_REVENUE";
    public const string OutputVat = "OUTPUT_VAT";
    public const string InputVat = "INPUT_VAT";
    public const string CostOfGoodsSold = "COST_OF_GOODS_SOLD";
    public const string Inventory = "INVENTORY";
    public const string GoodsReceivedNotInvoiced = "GOODS_RECEIVED_NOT_INVOICED";
    public const string AccountsPayable = "ACCOUNTS_PAYABLE";
    public const string CashVariance = "CASH_VARIANCE";
    /// <summary>Supplier invoiced more (debit) or less (credit) than the value booked when the goods were received.</summary>
    public const string PurchasePriceVariance = "PURCHASE_PRICE_VARIANCE";
    /// <summary>Supplier invoices for things that never went into stock (electricity, maintenance, services).</summary>
    public const string PurchaseExpenses = "PURCHASE_EXPENSES";
}

/// <summary>The goods receipt a supplier invoice is matched to, as Finance needs to know it.</summary>
/// <param name="Value">The amount booked to "goods received not invoiced" when the goods arrived.</param>
public sealed record GoodsReceipt(Guid PurchaseOrderId, Guid SupplierId, bool Received, decimal Value);

public static class InvoiceStatus
{
    public const string Open = "OPEN";
    public const string PartiallyPaid = "PARTIALLY_PAID";
    public const string Paid = "PAID";
    public const string Cancelled = "CANCELLED";
}

public sealed record JournalLineInput(string Account, decimal Debit, decimal Credit, string Description);

/// <summary>A balanced double-entry posting. <c>EventKey</c> makes a posting idempotent: the same key is only booked once.</summary>
public sealed class JournalEntryEntity
{
    private JournalEntryEntity() { } // EF Core

    public Guid Id { get; private set; }
    public string EventKey { get; private set; } = "";
    public string Description { get; private set; } = "";
    public Guid? ReferenceId { get; private set; }
    public DateTimeOffset PostedAt { get; private set; }
    public List<JournalLineEntity> Lines { get; private set; } = [];

    /// <summary>Creates a posting. Total debits must equal total credits.</summary>
    public static JournalEntryEntity Post(string eventKey, string description, Guid? referenceId,
        IReadOnlyList<JournalLineInput> lines, DateTimeOffset now)
    {
        if (lines.Sum(x => x.Debit) != lines.Sum(x => x.Credit))
            throw new ConflictException($"Journal entry {eventKey} is unbalanced.");
        var entry = new JournalEntryEntity
        {
            Id = Guid.NewGuid(), EventKey = eventKey, Description = description, ReferenceId = referenceId, PostedAt = now
        };
        entry.Lines.AddRange(lines.Select(x => JournalLineEntity.Create(entry.Id, x)));
        return entry;
    }
}

public sealed class JournalLineEntity
{
    private JournalLineEntity() { } // EF Core

    public Guid Id { get; private set; }
    public Guid JournalEntryId { get; private set; }
    public string AccountCode { get; private set; } = "";
    public decimal DebitAmount { get; private set; }
    public decimal CreditAmount { get; private set; }
    public string Description { get; private set; } = "";

    internal static JournalLineEntity Create(Guid entryId, JournalLineInput line) =>
        new()
        {
            Id = Guid.NewGuid(), JournalEntryId = entryId, AccountCode = line.Account,
            DebitAmount = line.Debit, CreditAmount = line.Credit, Description = line.Description
        };
}

/// <summary>A legacy ledger row, only read (the journal is the book of record).</summary>
public sealed class LedgerEntryEntity
{
    private LedgerEntryEntity() { } // EF Core

    public Guid Id { get; private set; }
    public string Type { get; private set; } = "";
    public decimal Amount { get; private set; }
    public string Description { get; private set; } = "";
    public Guid? ReferenceId { get; private set; }
    public DateTimeOffset RecordedAt { get; private set; }
}

/// <summary>A supplier's invoice that we owe. It is open until it is paid in one or several payments.</summary>
public sealed class SupplierInvoiceEntity
{
    private SupplierInvoiceEntity() { } // EF Core

    public Guid Id { get; private set; }
    public Guid SupplierId { get; private set; }
    public Guid? PurchaseOrderId { get; private set; }
    public string InvoiceNumber { get; private set; } = "";
    public decimal Subtotal { get; private set; }
    public decimal TaxAmount { get; private set; }
    public decimal TotalAmount { get; private set; }
    public decimal PaidAmount { get; private set; }
    public string Status { get; private set; } = InvoiceStatus.Open;
    public DateOnly IssueDate { get; private set; }
    public DateOnly? DueDate { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public long Version { get; private set; }

    public decimal Outstanding => TotalAmount - PaidAmount;

    /// <summary>
    /// Records a supplier invoice. When it names a purchase order, <paramref name="receipt"/> is that order's goods
    /// receipt: the order must exist, belong to the same supplier and have been received. (That the supplier exists
    /// and that the order has no other invoice are checked by the service, which can see the other records.)
    /// </summary>
    public static SupplierInvoiceEntity Create(Guid supplierId, Guid? purchaseOrderId, GoodsReceipt? receipt, string? invoiceNumber,
        decimal subtotal, decimal vatRate, DateOnly? issueDate, DateOnly? dueDate, DateOnly today, DateTimeOffset now)
    {
        if (supplierId == Guid.Empty || string.IsNullOrWhiteSpace(invoiceNumber) || subtotal <= 0 || vatRate is < 0 or > 100)
            throw new DomainValidationException("Invalid supplier invoice.");
        var issued = issueDate ?? today;
        if (dueDate is not null && dueDate < issued) throw new DomainValidationException("Due date cannot be before the issue date.");
        if (purchaseOrderId is { } orderId)
        {
            if (receipt is null || receipt.PurchaseOrderId != orderId)
                throw new DomainValidationException($"Purchase order not found: {orderId}");
            if (receipt.SupplierId != supplierId)
                throw new DomainValidationException("The purchase order belongs to another supplier.");
            if (!receipt.Received)
                throw new ConflictException("Only a received purchase order can be invoiced.");
        }

        var net = Money(subtotal);
        var tax = Money(net * vatRate / 100m);
        return new SupplierInvoiceEntity
        {
            Id = Guid.NewGuid(), SupplierId = supplierId, PurchaseOrderId = purchaseOrderId, InvoiceNumber = invoiceNumber.Trim(),
            Subtotal = net, TaxAmount = tax, TotalAmount = net + tax, Status = InvoiceStatus.Open,
            IssueDate = issued, DueDate = dueDate, CreatedAt = now
        };
    }

    /// <summary>
    /// The accounting entry for receiving the invoice: what we owe becomes a supplier payable.
    /// <list type="bullet">
    /// <item>Linked to a receipt: it clears exactly what the receipt put in "goods received not invoiced", so that
    /// account returns to zero; any difference between the invoice and the receipt is a purchase price variance.</item>
    /// <item>Not linked: nothing was received into stock, so the net amount is an expense.</item>
    /// </list>
    /// </summary>
    public IReadOnlyList<JournalLineInput> PostingLines(GoodsReceipt? receipt)
    {
        var lines = new List<JournalLineInput>();
        if (receipt is null)
        {
            lines.Add(new(AccountCodes.PurchaseExpenses, Subtotal, 0, "Invoice net amount (not stocked)"));
        }
        else
        {
            var received = Money(receipt.Value);
            if (received != 0) lines.Add(new(AccountCodes.GoodsReceivedNotInvoiced, received, 0, "Clear goods received"));
            var variance = Subtotal - received;
            if (variance > 0) lines.Add(new(AccountCodes.PurchasePriceVariance, variance, 0, "Invoiced above received value"));
            else if (variance < 0) lines.Add(new(AccountCodes.PurchasePriceVariance, 0, -variance, "Invoiced below received value"));
        }
        if (TaxAmount != 0) lines.Add(new(AccountCodes.InputVat, TaxAmount, 0, "Input VAT"));
        lines.Add(new(AccountCodes.AccountsPayable, 0, TotalAmount, "Supplier payable"));
        return lines;
    }

    /// <summary>Applies a payment: not more than is owed, and not on an invoice that is already settled or cancelled.</summary>
    public void ApplyPayment(decimal amount)
    {
        if (Status is InvoiceStatus.Paid or InvoiceStatus.Cancelled)
            throw new ConflictException("Invoice cannot accept more payments.");
        if (amount > Outstanding) throw new DomainValidationException("Payment exceeds outstanding invoice balance.");
        PaidAmount += amount;
        Status = PaidAmount == TotalAmount ? InvoiceStatus.Paid : InvoiceStatus.PartiallyPaid;
        Version++;
    }

    public static decimal Money(decimal value) => decimal.Round(value, 3, MidpointRounding.AwayFromZero);
}

/// <summary>
/// How a supplier is paid. A transfer and a cheque leave the bank account; cash is handed over from the store's
/// cash on hand.
/// </summary>
public static class SupplierPaymentMethods
{
    public const string Bank = "BANK";
    public const string Check = "CHECK";
    public const string Cash = "CASH";

    /// <summary>The method in its stored form (BANK, CHECK or CASH), or null when it is not one of them.
    /// BANK_TRANSFER and TRANSFER are accepted for BANK, which earlier clients sent.</summary>
    public static string? Normalize(string? method) => method?.Trim().ToUpperInvariant() switch
    {
        Bank or "BANK_TRANSFER" or "TRANSFER" => Bank,
        Check or "CHEQUE" => Check,
        Cash => Cash,
        _ => null
    };
}

public sealed class SupplierPaymentEntity
{
    private SupplierPaymentEntity() { } // EF Core

    public Guid Id { get; private set; }
    public string PaymentReference { get; private set; } = "";
    public Guid InvoiceId { get; private set; }
    public decimal Amount { get; private set; }
    public string PaymentMethod { get; private set; } = "";
    public DateOnly PaidDate { get; private set; }

    public bool IsCash => PaymentMethod == SupplierPaymentMethods.Cash;

    /// <summary>A payment needs a reference (its idempotency key), a positive amount and a known method.</summary>
    public static void ValidateRequest(string? reference, decimal amount, string? method)
    {
        if (string.IsNullOrWhiteSpace(reference) || amount <= 0 || string.IsNullOrWhiteSpace(method))
            throw new DomainValidationException("Payment reference, positive amount and payment method are required.");
        if (SupplierPaymentMethods.Normalize(method) is null)
            throw new DomainValidationException("Payment method must be BANK (transfer), CHECK or CASH.");
    }

    public static SupplierPaymentEntity Create(string reference, Guid invoiceId, decimal amount, string method, DateOnly paidDate) =>
        new()
        {
            Id = Guid.NewGuid(), PaymentReference = reference.Trim(), InvoiceId = invoiceId, Amount = amount,
            PaymentMethod = SupplierPaymentMethods.Normalize(method)
                ?? throw new DomainValidationException("Payment method must be BANK (transfer), CHECK or CASH."),
            PaidDate = paidDate
        };

    /// <summary>Paying a supplier reduces what we owe, and takes the money from the drawer (cash) or the bank.</summary>
    public IReadOnlyList<JournalLineInput> PostingLines() =>
    [
        new(AccountCodes.AccountsPayable, Amount, 0, "Reduce supplier payable"),
        new(IsCash ? AccountCodes.CashOnHand : AccountCodes.Bank, 0, Amount, "Supplier payment")
    ];
}

/// <summary>The bank paid out the card takings: they move from card clearing to the bank.</summary>
public static class CardSettlement
{
    public static void Validate(string? reference, decimal amount)
    {
        if (string.IsNullOrWhiteSpace(reference) || amount <= 0)
            throw new DomainValidationException("Settlement reference and positive amount are required.");
    }

    public static IReadOnlyList<JournalLineInput> PostingLines(decimal amount) =>
    [
        new(AccountCodes.Bank, amount, 0, "Card settlement received"),
        new(AccountCodes.CardClearing, 0, amount, "Clear card receivable")
    ];
}

/// <summary>The journal lines the books get for each business event, with the accounting rules in one place.</summary>
public static class AutomaticPostings
{
    /// <summary>A sale: money in (cash or card clearing), revenue and VAT out, and the cost of the goods taken from stock.</summary>
    public static IReadOnlyList<JournalLineInput> Sale(string paymentMethod, decimal net, decimal vat, decimal gross, decimal costOfGoodsSold)
    {
        var lines = new List<JournalLineInput>
        {
            new(paymentMethod == "CASH" ? AccountCodes.CashOnHand : AccountCodes.CardClearing, gross, 0, "Customer payment"),
            new(AccountCodes.SalesRevenue, 0, net, "Retail sale")
        };
        if (vat != 0) lines.Add(new(AccountCodes.OutputVat, 0, vat, "Output VAT"));
        if (costOfGoodsSold != 0)
        {
            lines.Add(new(AccountCodes.CostOfGoodsSold, costOfGoodsSold, 0, "Cost of goods sold"));
            lines.Add(new(AccountCodes.Inventory, 0, costOfGoodsSold, "Inventory consumed"));
        }
        return lines;
    }

    /// <summary>Goods written off: their cost leaves inventory as shrinkage (part of cost of goods sold). Empty at zero cost.</summary>
    public static IReadOnlyList<JournalLineInput> WriteOff(decimal cost, string reason) =>
        cost == 0 ? [] :
        [
            new(AccountCodes.CostOfGoodsSold, cost, 0, $"Shrinkage: {reason}"),
            new(AccountCodes.Inventory, 0, cost, "Inventory written off")
        ];

    /// <summary>Opening a till: the float is taken from the bank into the drawer. Empty when there is no float.</summary>
    public static IReadOnlyList<JournalLineInput> CashOpen(decimal openingFloat) =>
        openingFloat == 0 ? [] :
        [
            new(AccountCodes.CashOnHand, openingFloat, 0, "Opening float into drawer"),
            new(AccountCodes.Bank, 0, openingFloat, "Opening float withdrawn")
        ];

    /// <summary>Closing a till: the counted cash goes to the bank, the drawer is emptied, the difference is a variance. Empty when nothing moved.</summary>
    public static IReadOnlyList<JournalLineInput> CashClose(decimal expectedCash, decimal countedCash)
    {
        if (expectedCash == 0 && countedCash == 0) return [];
        var variance = countedCash - expectedCash;
        var lines = new List<JournalLineInput>();
        if (countedCash != 0) lines.Add(new(AccountCodes.Bank, countedCash, 0, "Cash deposited"));
        if (expectedCash != 0) lines.Add(new(AccountCodes.CashOnHand, 0, expectedCash, "Close cash drawer"));
        if (variance > 0) lines.Add(new(AccountCodes.CashVariance, 0, variance, "Cash overage"));
        else if (variance < 0) lines.Add(new(AccountCodes.CashVariance, -variance, 0, "Cash shortage"));
        return lines;
    }

    /// <summary>Received goods increase inventory against "goods received not invoiced". Empty for a free delivery.</summary>
    public static IReadOnlyList<JournalLineInput> GoodsReceived(decimal totalCost) =>
        totalCost == 0 ? [] :
        [
            new(AccountCodes.Inventory, totalCost, 0, "Inventory received"),
            new(AccountCodes.GoodsReceivedNotInvoiced, 0, totalCost, "Uninvoiced receipt")
        ];
}
