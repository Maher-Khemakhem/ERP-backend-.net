using System.Net;

namespace SupermarketErp.Api.Tests;

/// <summary>
/// The dinar has three decimals (millimes) and weights are kept to the gram. Each test stores a value with a third
/// decimal and reads back what the database really holds: until migration 0005 several columns kept two decimals
/// and SQL Server rounded silently (1.655 TND became 1.660, 0.755 kg became 0.760 kg).
/// </summary>
public sealed class PrecisionTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private ErpApi Api => fixture.Api;

    [Fact]
    public async Task No_money_or_quantity_column_keeps_fewer_than_three_decimals()
    {
        // Percentages (VAT rate, promotion discount) are the only decimals allowed two places.
        var narrow = await fixture.ScalarAsync<int>(@"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS c
            JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME AND t.TABLE_TYPE = 'BASE TABLE'
            WHERE c.DATA_TYPE IN ('decimal', 'numeric') AND c.NUMERIC_SCALE < 3
              AND c.COLUMN_NAME NOT IN ('vat_rate', 'discount_percent')");
        Assert.Equal(0, narrow);
    }

    [Fact]
    public async Task A_price_keeps_its_millimes()
    {
        var product = await Api.CreateProduct();

        await Api.SetPrice(product, 1.655m);

        Assert.Equal("1.655 TND", (await Api.GetOk($"/api/pricing/prices/{product}")).GetProperty("unitPrice").GetString());
        Assert.Equal(1.655m, await fixture.ScalarAsync<decimal>("SELECT unit_price FROM pricing.product_price WHERE product_id = @p", ("p", product)));
    }

    [Fact]
    public async Task Weighed_stock_and_weighed_sales_keep_the_gram()
    {
        var product = await Api.CreateProduct(unit: "WEIGHT");
        await Api.SetPrice(product, 2.5m);
        await Api.ReceiveStock(product, 1.235m, unitCost: 1.8m, unit: "WEIGHT");
        Assert.Equal(1.235m, await Api.Available(product));

        var session = await Api.OpenSession();
        var ticket = await Api.StartTransaction(session);
        await Api.AddLine(ticket, product, 0.755m, unit: "WEIGHT");
        var (status, body) = await Api.Complete(ticket, "CASH", 10m);
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        Assert.Equal(0.755m, await fixture.ScalarAsync<decimal>("SELECT value FROM pos.transaction_line WHERE transaction_id = @t", ("t", ticket)));
        // net 2.5 x 0.755 = 1.888 (1.8875 rounded), VAT 19 % = 0.359, line total (VAT included) = 2.247
        Assert.Equal(0.359m, await fixture.ScalarAsync<decimal>("SELECT vat_amount FROM pos.transaction_line WHERE transaction_id = @t", ("t", ticket)));
        Assert.Equal(2.247m, await fixture.ScalarAsync<decimal>("SELECT line_total FROM pos.transaction_line WHERE transaction_id = @t", ("t", ticket)));
        Assert.Equal(0.48m, await Api.Available(product));
    }

    [Fact]
    public async Task A_receipt_finer_than_a_gram_is_refused_instead_of_becoming_an_empty_lot()
    {
        var product = await Api.CreateProduct(unit: "WEIGHT");

        var (status, _) = await Api.Post("/api/inventory/receive-stock",
            new { productId = product, quantityValue = 0.0005m, unitType = "WEIGHT", unitCost = 1m });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM inventory.lot WHERE product_id = @p", ("p", product)));
    }

    [Fact]
    public async Task Purchase_order_costs_keep_their_millimes_through_receipt_and_books()
    {
        var product = await Api.CreateProduct();
        var order = await Api.CreateOrder(await Api.CreateSupplier(), (product, 3m, 1.555m)); // 4.665
        await Api.PlaceOrder(order);
        var lines = await Api.OrderLineIdsByProduct(order);
        var (status, body) = await Api.Receive(order, ErpApi.ReceiptLine(lines[product], 3m));
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        Assert.Equal(1.555m, await fixture.ScalarAsync<decimal>("SELECT unit_cost FROM procurement.purchase_order_line WHERE purchase_order_id = @o", ("o", order)));
        var accounts = ErpApi.Accounts(await Api.WaitForJournal($"goods-received:{order}"));
        Assert.Equal(4.665m, accounts["INVENTORY"].Debit);
        Assert.Equal(4.665m, accounts["GOODS_RECEIVED_NOT_INVOICED"].Credit);
    }

    [Fact]
    public async Task A_supplier_invoice_keeps_its_millimes_and_can_be_paid_exactly()
    {
        var (status, invoice) = await Api.Post("/api/finance/supplier-invoices",
            new { supplierId = await Api.CreateSupplier(), invoiceNumber = "INV-" + Guid.NewGuid().ToString("N")[..8], subtotal = 100.005m, vatRate = 19m });
        Assert.True(status == HttpStatusCode.OK, invoice.ToString());
        var id = invoice.GetProperty("id").GetGuid();

        Assert.Equal(119.006m, await fixture.ScalarAsync<decimal>("SELECT total_amount FROM finance.supplier_invoice WHERE id = @i", ("i", id)));
        Assert.Equal(119.006m, ErpApi.Accounts(await Api.WaitForJournal($"supplier-invoice:{id}"))["ACCOUNTS_PAYABLE"].Credit);

        var paid = await Api.PostOk($"/api/finance/supplier-invoices/{id}/payments",
            new { paymentReference = "PAY-" + Guid.NewGuid().ToString("N")[..8], amount = 119.006m, paymentMethod = "BANK" });
        Assert.Equal("PAID", paid.GetProperty("status").GetString()); // used to stay PARTIALLY_PAID with 0.004 left
        Assert.Equal(119.006m, await fixture.ScalarAsync<decimal>("SELECT paid_amount FROM finance.supplier_invoice WHERE id = @i", ("i", id)));
    }

    [Fact]
    public async Task Cash_drawer_amounts_keep_their_millimes()
    {
        var session = await Api.OpenSession(openingFloat: 50.125m);
        Assert.Equal(50.125m, await Api.ExpectedCash(session));

        var (status, body) = await Api.CloseSession(session, 50.1255m); // counted to the millime: 50.126
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        Assert.Equal(50.126m, await fixture.ScalarAsync<decimal>("SELECT counted_cash FROM pos.cash_session WHERE id = @s", ("s", session)));
        var accounts = ErpApi.Accounts(await Api.WaitForJournal($"cash-close:{session}"));
        Assert.Equal(50.125m, accounts["CASH_ON_HAND"].Credit);
        Assert.Equal(50.126m, accounts["BANK"].Debit);
        Assert.Equal(0.001m, accounts["CASH_VARIANCE"].Credit);
    }
}
