using System.Net;

namespace SupermarketErp.Api.Tests;

/// <summary>
/// Business rules shared with the Java backend: expired stock is not sold and leaves through a write-off, an empty
/// ticket cannot be paid, the opening float is booked, suppliers with orders are kept, and the last admin stays.
/// </summary>
public sealed class BusinessRuleTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private ErpApi Api => fixture.Api;

    [Fact]
    public async Task Expired_lots_are_not_sold_and_a_write_off_books_their_cost_as_shrinkage()
    {
        var product = await Api.CreateProduct(perishable: true);
        await Api.SetPrice(product, 10m);
        var today = DateOnly.FromDateTime(DateTime.Today);
        await Api.ReceiveStock(product, 5, unitCost: 2m, lotNumber: "EXPIRED", expiry: today.AddDays(-1));
        await Api.ReceiveStock(product, 1, unitCost: 3m, lotNumber: "FRESH", expiry: today.AddDays(5));

        var session = await Api.OpenSession();
        var tooMuch = await Api.StartTransaction(session);
        await Api.AddLine(tooMuch, product, 2);
        var (refused, _) = await Api.Complete(tooMuch, "CASH", 100m);
        Assert.Equal(HttpStatusCode.Conflict, refused); // only the fresh unit can be sold

        var sale = await Api.StartTransaction(session);
        await Api.AddLine(sale, product, 1);
        var (sold, body) = await Api.Complete(sale, "CASH", 100m);
        Assert.True(sold == HttpStatusCode.OK, body.ToString());
        var saleJournal = ErpApi.Accounts(await Api.WaitForJournal($"sale:{sale}"));
        Assert.Equal(3m, saleJournal["COST_OF_GOODS_SOLD"].Debit); // the fresh lot's cost, not the expired one's

        var expiredLot = (await Api.Stock(product)).GetProperty("lots").EnumerateArray()
            .Single(lot => lot.GetProperty("lotNumber").GetString() == "EXPIRED");
        var writeOff = await Api.PostOk("/api/inventory/write-off", new
        {
            productId = product, lotId = Guid.Parse(expiredLot.GetProperty("id").GetString()!),
            quantityValue = 5, unitType = "EACH", reason = "Expired"
        });
        Assert.Equal(10m, ErpApi.Money(writeOff.GetProperty("cost")));
        Assert.Equal(0m, await Api.Available(product));

        var shrinkage = await ErpApi.Eventually(
            async () => (await Api.GetOk("/api/finance/journals")).EnumerateArray()
                .Where(j => j.GetProperty("eventKey").GetString()!.StartsWith("write-off:")
                            && j.GetProperty("referenceId").GetString() == expiredLot.GetProperty("id").GetString())
                .ToArray(),
            journals => journals.Length == 1, "write-off journal");
        ErpApi.AssertBalanced(shrinkage[0]);
        var accounts = ErpApi.Accounts(shrinkage[0]);
        Assert.Equal(10m, accounts["COST_OF_GOODS_SOLD"].Debit);
        Assert.Equal(10m, accounts["INVENTORY"].Credit);
    }

    [Fact]
    public async Task Write_off_cannot_take_more_than_the_unreserved_quantity()
    {
        var product = await Api.ProductWithStock(price: 5m, quantity: 2, unitCost: 1m);
        var lot = (await Api.Stock(product)).GetProperty("lots")[0].GetProperty("id").GetString();

        var (status, _) = await Api.Post("/api/inventory/write-off", new
        {
            productId = product, lotId = Guid.Parse(lot!), quantityValue = 3, unitType = "EACH", reason = "Broken"
        });

        Assert.Equal(HttpStatusCode.Conflict, status);
    }

    [Fact]
    public async Task An_empty_ticket_cannot_be_completed()
    {
        var session = await Api.OpenSession();
        var ticket = await Api.StartTransaction(session);

        var (status, _) = await Api.Complete(ticket, "CASH", 0m);

        Assert.Equal(HttpStatusCode.Conflict, status);
    }

    [Fact]
    public async Task The_opening_float_moves_from_the_bank_into_the_drawer()
    {
        var session = await Api.OpenSession(openingFloat: 75m);

        var journal = await Api.WaitForJournal($"cash-open:{session}");

        ErpApi.AssertBalanced(journal);
        var accounts = ErpApi.Accounts(journal);
        Assert.Equal(75m, accounts["CASH_ON_HAND"].Debit);
        Assert.Equal(75m, accounts["BANK"].Credit);
    }

    [Fact]
    public async Task A_supplier_with_purchase_orders_cannot_be_deleted()
    {
        var product = await Api.CreateProduct();
        var supplier = await Api.CreateSupplier();
        await Api.CreateOrder(supplier, (product, 1, 1m));

        var (status, _) = await Api.Send(HttpMethod.Delete, $"/api/procurement/suppliers/{supplier}");

        Assert.Equal(HttpStatusCode.Conflict, status);
    }

    [Fact]
    public async Task The_last_enabled_admin_cannot_be_disabled_or_demoted()
    {
        var admin = (await Api.GetOk("/api/auth/users")).EnumerateArray()
            .Single(user => user.GetProperty("username").GetString() == "admin").GetProperty("id").GetGuid();

        var (disabled, _) = await Api.Send(HttpMethod.Patch, $"/api/auth/users/{admin}/enabled", new { enabled = false });
        var (demoted, _) = await Api.Send(HttpMethod.Patch, $"/api/auth/users/{admin}/roles", new { roles = new[] { "MANAGER" } });

        Assert.Equal(HttpStatusCode.Conflict, disabled);
        Assert.Equal(HttpStatusCode.Conflict, demoted);
    }

    [Fact]
    public async Task A_malformed_body_is_a_bad_request_not_a_server_error()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/procurement/suppliers")
        {
            Content = new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json")
        };
        using var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
