using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SupermarketErp.Api.Tests;

/// <summary>
/// Characterization tests for accounting: supplier invoices (VAT, payable), supplier payments (partial, full,
/// idempotent), card settlement, the profit-and-loss report and who may see the books.
/// This class owns its database, so the report totals are exact.
/// </summary>
public sealed class FinanceAccountingTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private ErpApi Api => fixture.Api;

    // ---- supplier invoices -----------------------------------------------------------------

    [Fact]
    public async Task An_invoice_without_a_receipt_adds_vat_and_posts_an_expense_input_vat_and_payable()
    {
        var supplier = await Api.CreateSupplier();

        var invoice = await CreateInvoice(supplier, Number(), 100m, vatRate: 19m);

        Assert.Equal("100.000 TND", invoice.GetProperty("subtotal").GetString());
        Assert.Equal("19.000 TND", invoice.GetProperty("taxAmount").GetString());
        Assert.Equal("119.000 TND", invoice.GetProperty("total").GetString());
        Assert.Equal("0.000 TND", invoice.GetProperty("paidAmount").GetString());
        Assert.Equal("119.000 TND", invoice.GetProperty("outstanding").GetString());
        Assert.Equal("OPEN", invoice.GetProperty("status").GetString());

        var journal = await Api.WaitForJournal($"supplier-invoice:{invoice.GetProperty("id").GetGuid()}");
        ErpApi.AssertBalanced(journal);
        var accounts = ErpApi.Accounts(journal);
        Assert.Equal(100m, accounts["PURCHASE_EXPENSES"].Debit); // nothing was received into stock (electricity, services...)
        Assert.False(accounts.ContainsKey("GOODS_RECEIVED_NOT_INVOICED"));
        Assert.Equal(19m, accounts["INPUT_VAT"].Debit);
        Assert.Equal(119m, accounts["ACCOUNTS_PAYABLE"].Credit);
        Assert.Contains((await Api.GetOk("/api/finance/supplier-invoices")).EnumerateArray(),
            i => i.GetProperty("id").GetGuid() == invoice.GetProperty("id").GetGuid());
    }

    // ---- matching invoices to goods receipts -----------------------------------------------

    [Fact]
    public async Task An_invoice_for_a_receipt_clears_exactly_what_the_receipt_booked()
    {
        var (supplier, order) = await ReceivedOrder(quantity: 10m, unitCost: 4.5m); // 45.000 received

        var invoice = await CreateInvoice(supplier, Number(), 45m, vatRate: 19m, order: order);

        Assert.Equal(order, invoice.GetProperty("purchaseOrderId").GetGuid());
        var accounts = ErpApi.Accounts(await Api.WaitForJournal($"supplier-invoice:{invoice.GetProperty("id").GetGuid()}"));
        var receipt = ErpApi.Accounts(await Api.WaitForJournal($"goods-received:{order}"));
        Assert.Equal(receipt["GOODS_RECEIVED_NOT_INVOICED"].Credit, accounts["GOODS_RECEIVED_NOT_INVOICED"].Debit); // back to zero
        Assert.False(accounts.ContainsKey("PURCHASE_PRICE_VARIANCE"));
        Assert.False(accounts.ContainsKey("PURCHASE_EXPENSES"));
        Assert.Equal(8.55m, accounts["INPUT_VAT"].Debit);
        Assert.Equal(53.55m, accounts["ACCOUNTS_PAYABLE"].Credit);
    }

    [Fact]
    public async Task A_difference_between_the_invoice_and_the_receipt_is_a_purchase_price_variance()
    {
        var before = await ProfitAndLoss();
        var (dearer, dearerOrder) = await ReceivedOrder(quantity: 30m, unitCost: 1.55m);  // 46.500 received
        var (cheaper, cheaperOrder) = await ReceivedOrder(quantity: 10m, unitCost: 5m);   // 50.000 received

        var above = await CreateInvoice(dearer, Number(), 48m, vatRate: 7m, order: dearerOrder);   // invoiced 1.500 more
        var below = await CreateInvoice(cheaper, Number(), 49m, vatRate: 0m, order: cheaperOrder); // invoiced 1.000 less

        var aboveLines = ErpApi.Accounts(await Api.WaitForJournal($"supplier-invoice:{above.GetProperty("id").GetGuid()}"));
        Assert.Equal(46.5m, aboveLines["GOODS_RECEIVED_NOT_INVOICED"].Debit);
        Assert.Equal(1.5m, aboveLines["PURCHASE_PRICE_VARIANCE"].Debit);
        Assert.Equal(3.36m, aboveLines["INPUT_VAT"].Debit);
        Assert.Equal(51.36m, aboveLines["ACCOUNTS_PAYABLE"].Credit);
        var belowLines = ErpApi.Accounts(await Api.WaitForJournal($"supplier-invoice:{below.GetProperty("id").GetGuid()}"));
        Assert.Equal(50m, belowLines["GOODS_RECEIVED_NOT_INVOICED"].Debit);
        Assert.Equal(1m, belowLines["PURCHASE_PRICE_VARIANCE"].Credit);
        Assert.Equal(49m, belowLines["ACCOUNTS_PAYABLE"].Credit);

        var after = await ProfitAndLoss();
        Assert.Equal(-0.5m, ErpApi.Money(after.GetProperty("purchasePriceVariance")) - ErpApi.Money(before.GetProperty("purchasePriceVariance")));
        Assert.Equal(-0.5m, ErpApi.Money(after.GetProperty("netProfit")) - ErpApi.Money(before.GetProperty("netProfit")));
    }

    [Fact]
    public async Task An_invoice_names_an_existing_supplier_and_a_received_order_of_that_supplier()
    {
        var supplier = await Api.CreateSupplier();
        var (otherSupplier, otherOrder) = await ReceivedOrder(quantity: 1m, unitCost: 10m);
        var product = await Api.CreateProduct();
        var placedOnly = await Api.CreateOrder(supplier, (product, 1m, 10m));
        await Api.PlaceOrder(placedOnly);

        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(Guid.NewGuid(), Number(), 10m, 19m)).Status);                // unknown supplier
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, Number(), 10m, 19m, order: Guid.NewGuid())).Status); // unknown order
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, Number(), 10m, 19m, order: otherOrder)).Status);    // another supplier's order
        Assert.Equal(HttpStatusCode.Conflict, (await TryInvoice(supplier, Number(), 10m, 19m, order: placedOnly)).Status);      // goods not received yet

        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.supplier_invoice WHERE supplier_id = @s", ("s", supplier)));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.supplier_invoice WHERE supplier_id = @s", ("s", otherSupplier)));
    }

    [Fact]
    public async Task A_receipt_is_invoiced_only_once()
    {
        var (supplier, order) = await ReceivedOrder(quantity: 2m, unitCost: 10m);
        await CreateInvoice(supplier, Number(), 20m, vatRate: 19m, order: order);

        Assert.Equal(HttpStatusCode.Conflict, (await TryInvoice(supplier, Number(), 20m, 19m, order: order)).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.supplier_invoice WHERE purchase_order_id = @o", ("o", order)));
    }

    [Fact]
    public async Task Procurement_can_see_whether_each_order_is_invoiced_and_paid()
    {
        var (supplier, order) = await ReceivedOrder(quantity: 2m, unitCost: 10m);
        var invoice = await CreateInvoice(supplier, Number(), 20m, vatRate: 0m, order: order);
        await Pay(invoice.GetProperty("id").GetGuid(), "PAY-" + Guid.NewGuid().ToString("N")[..8], 5m, "BANK");

        using var response = await Send("INVENTORY_MANAGER", "/api/finance/purchase-order-billing");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var billing = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .Single(b => b.GetProperty("purchaseOrderId").GetGuid() == order);
        Assert.Equal(invoice.GetProperty("invoiceNumber").GetString(), billing.GetProperty("invoiceNumber").GetString());
        Assert.Equal("PARTIALLY_PAID", billing.GetProperty("status").GetString());
        Assert.Equal("15.000 TND", billing.GetProperty("outstanding").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("CASHIER", "/api/finance/purchase-order-billing")).StatusCode);
    }

    [Fact]
    public async Task An_invoice_without_vat_has_no_input_vat_line()
    {
        var invoice = await CreateInvoice(await Api.CreateSupplier(), "INV-" + Guid.NewGuid().ToString("N")[..8], 80.5m, vatRate: 0m);

        Assert.Equal("80.500 TND", invoice.GetProperty("total").GetString());
        var accounts = ErpApi.Accounts(await Api.WaitForJournal($"supplier-invoice:{invoice.GetProperty("id").GetGuid()}"));
        Assert.False(accounts.ContainsKey("INPUT_VAT"));
        Assert.Equal(80.5m, accounts["ACCOUNTS_PAYABLE"].Credit);
    }

    [Fact]
    public async Task Invoice_input_is_validated_and_numbers_are_unique()
    {
        var supplier = await Api.CreateSupplier();
        var number = "INV-" + Guid.NewGuid().ToString("N")[..8];
        var today = DateOnly.FromDateTime(DateTime.Today);

        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(Guid.Empty, number, 10m, 19m)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, "  ", 10m, 19m)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, number, 0m, 19m)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, number, 10m, -1m)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, number, 10m, 101m)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryInvoice(supplier, number, 10m, 19m, issue: today, due: today.AddDays(-1))).Status);

        Assert.Equal(HttpStatusCode.OK, (await TryInvoice(supplier, number, 10m, 19m)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await TryInvoice(supplier, number, 10m, 19m)).Status); // same invoice number
    }

    // ---- supplier payments -----------------------------------------------------------------

    [Fact]
    public async Task An_invoice_is_paid_in_parts_until_it_is_settled()
    {
        var invoice = await CreateInvoice(await Api.CreateSupplier(), "INV-" + Guid.NewGuid().ToString("N")[..8], 100m, 19m); // 119.000
        var id = invoice.GetProperty("id").GetGuid();
        var first = "PAY-" + Guid.NewGuid().ToString("N")[..8];
        var second = "PAY-" + Guid.NewGuid().ToString("N")[..8];

        var partial = await Pay(id, first, 50m, "bank_transfer");
        Assert.Equal("PARTIALLY_PAID", partial.GetProperty("status").GetString());
        Assert.Equal("50.000 TND", partial.GetProperty("paidAmount").GetString());
        Assert.Equal("69.000 TND", partial.GetProperty("outstanding").GetString());
        var firstJournal = ErpApi.Accounts(await Api.WaitForJournal($"supplier-payment:{first}"));
        Assert.Equal(50m, firstJournal["ACCOUNTS_PAYABLE"].Debit);
        Assert.Equal(50m, firstJournal["BANK"].Credit);

        var settled = await Pay(id, second, 69m, "cash");
        Assert.Equal("PAID", settled.GetProperty("status").GetString());
        Assert.Equal("0.000 TND", settled.GetProperty("outstanding").GetString());
        var secondJournal = ErpApi.Accounts(await Api.WaitForJournal($"supplier-payment:{second}"));
        Assert.Equal(69m, secondJournal["CASH_ON_HAND"].Credit); // paid in cash: out of the drawer, not the bank

        Assert.Equal(HttpStatusCode.Conflict, (await TryPay(id, "PAY-" + Guid.NewGuid().ToString("N")[..8], 1m, "CASH")).Status); // already paid
    }

    [Fact]
    public async Task A_cheque_is_paid_from_the_bank_and_cash_from_the_drawer()
    {
        var invoice = await CreateInvoice(await Api.CreateSupplier(), "INV-" + Guid.NewGuid().ToString("N")[..8], 30m, 0m);
        var id = invoice.GetProperty("id").GetGuid();
        var cheque = "CHQ-" + Guid.NewGuid().ToString("N")[..8];
        var cash = "ESP-" + Guid.NewGuid().ToString("N")[..8];

        await Pay(id, cheque, 10m, "CHECK");
        await Pay(id, cash, 20m, "CASH");

        var chequeJournal = ErpApi.Accounts(await Api.WaitForJournal($"supplier-payment:{cheque}"));
        Assert.Equal(10m, chequeJournal["ACCOUNTS_PAYABLE"].Debit);
        Assert.Equal(10m, chequeJournal["BANK"].Credit);
        Assert.False(chequeJournal.ContainsKey("CASH_ON_HAND"));

        var cashJournal = ErpApi.Accounts(await Api.WaitForJournal($"supplier-payment:{cash}"));
        Assert.Equal(20m, cashJournal["ACCOUNTS_PAYABLE"].Debit);
        Assert.Equal(20m, cashJournal["CASH_ON_HAND"].Credit);
        Assert.False(cashJournal.ContainsKey("BANK"));
    }

    [Fact]
    public async Task A_payment_cannot_exceed_the_balance_and_must_be_complete()
    {
        var invoice = await CreateInvoice(await Api.CreateSupplier(), "INV-" + Guid.NewGuid().ToString("N")[..8], 100m, 0m);
        var id = invoice.GetProperty("id").GetGuid();
        var reference = "PAY-" + Guid.NewGuid().ToString("N")[..8];

        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(id, reference, 100.001m, "CASH")).Status); // more than owed
        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(id, " ", 10m, "CASH")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(id, reference, 0m, "CASH")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(id, reference, 10m, " ")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(id, reference, 10m, "CARD")).Status); // not a supplier payment method
        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(Guid.NewGuid(), reference, 10m, "CASH")).Status); // unknown invoice
        Assert.Equal("OPEN", (await InvoiceById(id)).GetProperty("status").GetString());
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.supplier_payment WHERE invoice_id = @i", ("i", id)));
    }

    [Fact]
    public async Task Repeating_a_payment_reference_does_not_pay_twice()
    {
        var invoice = await CreateInvoice(await Api.CreateSupplier(), "INV-" + Guid.NewGuid().ToString("N")[..8], 100m, 0m);
        var other = await CreateInvoice(await Api.CreateSupplier(), "INV-" + Guid.NewGuid().ToString("N")[..8], 100m, 0m);
        var id = invoice.GetProperty("id").GetGuid();
        var reference = "PAY-" + Guid.NewGuid().ToString("N")[..8];
        await Pay(id, reference, 40m, "BANK");

        var again = await Pay(id, reference, 40m, "BANK"); // a retried request

        Assert.Equal("40.000 TND", again.GetProperty("paidAmount").GetString());
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.supplier_payment WHERE payment_reference = @r", ("r", reference)));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.journal_entry WHERE event_key = @k", ("k", $"supplier-payment:{reference}")));
        Assert.Equal(HttpStatusCode.BadRequest, (await TryPay(other.GetProperty("id").GetGuid(), reference, 40m, "BANK")).Status); // belongs to another invoice
    }

    // ---- card settlement -------------------------------------------------------------------

    [Fact]
    public async Task A_card_settlement_moves_money_from_card_clearing_to_the_bank_once()
    {
        var reference = "SETTLE-" + Guid.NewGuid().ToString("N")[..8];

        await Api.PostOk("/api/finance/settlements/card", new { settlementReference = reference, amount = 250.5m });
        await Api.PostOk("/api/finance/settlements/card", new { settlementReference = reference, amount = 250.5m }); // retry

        var journal = await Api.WaitForJournal($"card-settlement:{reference}");
        ErpApi.AssertBalanced(journal);
        var accounts = ErpApi.Accounts(journal);
        Assert.Equal(250.5m, accounts["BANK"].Debit);
        Assert.Equal(250.5m, accounts["CARD_CLEARING"].Credit);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM finance.journal_entry WHERE event_key = @k", ("k", $"card-settlement:{reference}")));
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.Post("/api/finance/settlements/card", new { settlementReference = " ", amount = 10m })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.Post("/api/finance/settlements/card", new { settlementReference = "X", amount = 0m })).Status);
    }

    // ---- reports ---------------------------------------------------------------------------

    [Fact]
    public async Task The_profit_and_loss_report_adds_up_the_journals_of_the_period()
    {
        // price 10 x 2 = 20 net revenue, 3.8 VAT, cost 4 x 2 = 8; the drawer is 3.8 short at close
        var product = await Api.ProductWithStock(price: 10m, quantity: 10, unitCost: 4m);
        var session = await Api.OpenSession(openingFloat: 50m);
        var ticket = await Api.StartTransaction(session);
        await Api.AddLine(ticket, product, 2);
        await Api.Complete(ticket, "CASH", 100m);
        await Api.CloseSession(session, 70m);
        await Api.WaitForJournal($"sale:{ticket}");
        await Api.WaitForJournal($"cash-close:{session}");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var report = await Api.GetOk($"/api/finance/reports/profit-and-loss?from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}");

        Assert.Equal("20.000 TND", report.GetProperty("revenue").GetString());
        Assert.Equal("3.800 TND", report.GetProperty("outputVat").GetString());
        Assert.Equal("8.000 TND", report.GetProperty("costOfGoodsSold").GetString());
        Assert.Equal("12.000 TND", report.GetProperty("grossProfit").GetString());
        Assert.Equal("-3.800 TND", report.GetProperty("cashVariance").GetString());
        // Other tests of this class book supplier invoices on the same day, so check how net profit is made up:
        // gross profit + cash variance + purchase price variance - expenses (12 - 3.8 = 8.2 without any invoice).
        Assert.Equal(
            8.2m + ErpApi.Money(report.GetProperty("purchasePriceVariance")) - ErpApi.Money(report.GetProperty("purchaseExpenses")),
            ErpApi.Money(report.GetProperty("netProfit")));
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.Send(HttpMethod.Get, "/api/finance/reports/profit-and-loss?from=2026-03-02&to=2026-03-01")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Api.Send(HttpMethod.Get, "/api/finance/reports/profit-and-loss")).Status); // defaults to this month
    }

    [Fact]
    public async Task The_ledger_lists_the_lines_of_every_journal()
    {
        var reference = "SETTLE-" + Guid.NewGuid().ToString("N")[..8];
        await Api.PostOk("/api/finance/settlements/card", new { settlementReference = reference, amount = 12m });
        var journal = await Api.WaitForJournal($"card-settlement:{reference}");

        var ledger = (await Api.GetOk("/api/finance/ledger")).EnumerateArray().Where(e => e.GetProperty("description").GetString()!.Contains(reference)).ToArray();

        Assert.Equal(2, ledger.Length);
        Assert.Contains(ledger, e => e.GetProperty("entryType").GetString() == "BANK" && e.GetProperty("amount").GetString() == "12.000 TND");
        Assert.Contains(ledger, e => e.GetProperty("entryType").GetString() == "CARD_CLEARING");
        Assert.Equal(2, journal.GetProperty("lines").GetArrayLength());
    }

    // ---- who may see the books -------------------------------------------------------------

    [Fact]
    public async Task Only_admins_managers_and_accountants_can_use_finance()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send("ACCOUNTANT", "/api/finance/journals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("MANAGER", "/api/finance/journals")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("CASHIER", "/api/finance/journals")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("INVENTORY_MANAGER", "/api/finance/supplier-invoices")).StatusCode);
        using var anonymous = fixture.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/finance/journals")).StatusCode);
    }

    [Fact]
    public async Task Accountants_can_read_purchase_orders_but_cashiers_cannot()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send("ACCOUNTANT", "/api/procurement/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("INVENTORY_MANAGER", "/api/procurement/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("CASHIER", "/api/procurement/orders")).StatusCode);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static string Number() => "INV-" + Guid.NewGuid().ToString("N")[..8];

    private async Task<(HttpStatusCode Status, JsonElement Body)> TryInvoice(Guid supplier, string number, decimal subtotal, decimal vat,
        DateOnly? issue = null, DateOnly? due = null, Guid? order = null) =>
        await Api.Post("/api/finance/supplier-invoices", new
        {
            supplierId = supplier, purchaseOrderId = order, invoiceNumber = number, subtotal, vatRate = vat, issueDate = issue, dueDate = due
        });

    private async Task<JsonElement> CreateInvoice(Guid supplier, string number, decimal subtotal, decimal vatRate, Guid? order = null)
    {
        var (status, body) = await TryInvoice(supplier, number, subtotal, vatRate, order: order);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body;
    }

    /// <summary>A new supplier and a one-line order from it that has been placed and received.</summary>
    private async Task<(Guid Supplier, Guid Order)> ReceivedOrder(decimal quantity, decimal unitCost)
    {
        var supplier = await Api.CreateSupplier();
        var product = await Api.CreateProduct();
        var order = await Api.CreateOrder(supplier, (product, quantity, unitCost));
        await Api.PlaceOrder(order);
        var lines = await Api.OrderLineIdsByProduct(order);
        var (status, body) = await Api.Receive(order, ErpApi.ReceiptLine(lines[product], quantity));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return (supplier, order);
    }

    private Task<JsonElement> ProfitAndLoss()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return Api.GetOk($"/api/finance/reports/profit-and-loss?from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}");
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> TryPay(Guid invoice, string reference, decimal amount, string method) =>
        Api.Post($"/api/finance/supplier-invoices/{invoice}/payments", new { paymentReference = reference, amount, paymentMethod = method });

    private async Task<JsonElement> Pay(Guid invoice, string reference, decimal amount, string method)
    {
        var (status, body) = await TryPay(invoice, reference, amount, method);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body;
    }

    private async Task<JsonElement> InvoiceById(Guid id) =>
        (await Api.GetOk("/api/finance/supplier-invoices")).EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);

    /// <summary>GET as a user with the given role (created on demand by the admin).</summary>
    private async Task<HttpResponseMessage> Send(string role, string url)
    {
        var username = "u" + role.ToLowerInvariant().Replace("_", "") + Guid.NewGuid().ToString("N")[..6];
        await Api.PostOk("/api/auth/users", new { username, displayName = username, password = "Str0ng-Test-Passw0rd!", roles = new[] { role } });
        using var anonymous = fixture.Factory.CreateClient();
        var login = await anonymous.PostAsJsonAsync("/api/auth/login", new { username, password = "Str0ng-Test-Passw0rd!" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await fixture.Factory.CreateClient().SendAsync(request);
    }
}
