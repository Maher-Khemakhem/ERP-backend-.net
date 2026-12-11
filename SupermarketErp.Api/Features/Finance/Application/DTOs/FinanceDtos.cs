namespace SupermarketErp.Api.Features.Finance;

public sealed record CreateInvoiceRequest(
    Guid SupplierId,
    Guid? PurchaseOrderId,
    string InvoiceNumber,
    decimal Subtotal,
    decimal VatRate,
    DateOnly? IssueDate,
    DateOnly? DueDate);
public sealed record PayInvoiceRequest(
    string PaymentReference,
    decimal Amount,
    string PaymentMethod,
    DateOnly? PaidDate);
public sealed record CardSettlementRequest(
    string SettlementReference,
    decimal Amount,
    DateOnly? SettlementDate);
public sealed record LedgerEntryView(
    Guid Id,
    string EntryType,
    string Amount,
    string Description,
    Guid? ReferenceId,
    string CreatedAt);
public sealed record JournalLineView(
    Guid Id,
    string Account,
    string Debit,
    string Credit,
    string Description);
public sealed record JournalView(
    Guid Id,
    string EventKey,
    string Description,
    Guid? ReferenceId,
    string PostedAt,
    IReadOnlyList<JournalLineView> Lines,
    // The supplier of the invoice or purchase order the entry refers to, when there is one.
    string? SupplierName = null);
public sealed record ProfitAndLossView(
    string From,
    string To,
    string Revenue,
    string OutputVat,
    string CostOfGoodsSold,
    string CashVariance,
    string PurchasePriceVariance,
    string PurchaseExpenses,
    string GrossProfit,
    string NetProfit);
/// <summary>Where a purchase order stands in Finance: its invoice, the invoice status and what is still owed.</summary>
public sealed record OrderBillingView(
    Guid PurchaseOrderId,
    Guid InvoiceId,
    string InvoiceNumber,
    string Status,
    string Total,
    string Outstanding);
public sealed record InvoiceView(
    Guid Id,
    Guid SupplierId,
    Guid? PurchaseOrderId,
    string InvoiceNumber,
    string Subtotal,
    string TaxAmount,
    string Total,
    string PaidAmount,
    string Outstanding,
    string Status,
    string IssueDate,
    string? DueDate);
