using System.Net;
using System.Text.Json;

namespace SupermarketErp.Api.Tests;

/// <summary>Placing a purchase order e-mails it to the supplier in the background, and the order shows the outcome.</summary>
public sealed class PurchaseOrderEmailTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private ErpApi Api => fixture.Api;

    [Fact]
    public async Task Placing_an_order_emails_it_to_the_supplier()
    {
        var address = $"orders-{Guid.NewGuid():N}@supplier.test";
        var supplier = await CreateSupplier(address);
        var product = await Api.CreateProduct();
        var order = await Api.CreateOrder(supplier, (product, 12m, 2.5m));

        Assert.Equal(JsonValueKind.Null, (await Api.Order(order)).GetProperty("supplierEmail").ValueKind); // drafts are not sent

        await Api.PlaceOrder(order);
        var sent = await WaitForEmailStatus(order, "SENT");

        Assert.Equal(address, sent.GetProperty("to").GetString());
        Assert.False(string.IsNullOrEmpty(sent.GetProperty("sentAt").GetString()));
        var message = Assert.Single(fixture.Emails.Sent, m => m.To == address);
        var number = order.ToString("N")[..8].ToUpperInvariant();
        Assert.Contains($"#{number}", message.Subject);
        Assert.Contains("30,000 TND", message.TextBody);   // 12 x 2.5, French format
        Assert.Contains("30,000 TND", message.HtmlBody);
    }

    [Fact]
    public async Task A_supplier_without_an_address_is_reported_and_the_order_can_be_resent_once_it_has_one()
    {
        var supplier = await CreateSupplier(null);
        var product = await Api.CreateProduct();
        var order = await Api.CreateOrder(supplier, (product, 1m, 1m));

        await Api.PlaceOrder(order);
        var notSent = await WaitForEmailStatus(order, "NOT_SENT");
        Assert.Contains("adresse e-mail", notSent.GetProperty("error").GetString());
        Assert.Equal("PLACED", (await Api.Order(order)).GetProperty("status").GetString()); // the order itself is placed

        var address = $"fixed-{Guid.NewGuid():N}@supplier.test";
        Assert.Equal(HttpStatusCode.OK, (await Api.Send(HttpMethod.Put, $"/api/procurement/suppliers/{supplier}",
            new { name = "Supplier with address", contactEmail = address })).Status);
        await Api.PostOk($"/api/procurement/orders/{order}/send-email");

        Assert.Equal(address, (await WaitForEmailStatus(order, "SENT")).GetProperty("to").GetString());
        Assert.Single(fixture.Emails.Sent, m => m.To == address);
    }

    [Fact]
    public async Task A_mail_server_failure_is_recorded_without_undoing_the_order()
    {
        var address = $"down-{Guid.NewGuid():N}@supplier.test";
        fixture.Emails.FailFor = address;
        try
        {
            var order = await Api.CreateOrder(await CreateSupplier(address), (await Api.CreateProduct(), 1m, 1m));
            await Api.PlaceOrder(order);

            var notSent = await WaitForEmailStatus(order, "NOT_SENT");
            Assert.Contains("Connection refused", notSent.GetProperty("error").GetString());
            Assert.Equal("PLACED", (await Api.Order(order)).GetProperty("status").GetString());
        }
        finally
        {
            fixture.Emails.FailFor = null;
        }
    }

    [Fact]
    public async Task Only_a_placed_order_can_be_resent()
    {
        var order = await Api.CreateOrder(await CreateSupplier("x@supplier.test"), (await Api.CreateProduct(), 1m, 1m));

        Assert.Equal(HttpStatusCode.Conflict, (await Api.Post($"/api/procurement/orders/{order}/send-email")).Status); // draft
        await Api.PostOk($"/api/procurement/orders/{order}/cancel");
        Assert.Equal(HttpStatusCode.Conflict, (await Api.Post($"/api/procurement/orders/{order}/send-email")).Status); // cancelled
    }

    private async Task<Guid> CreateSupplier(string? email) =>
        (await Api.PostOk("/api/procurement/suppliers", new { name = "Supplier " + Guid.NewGuid().ToString("N")[..8], contactEmail = email }))
        .GetProperty("id").GetGuid();

    private async Task<JsonElement> WaitForEmailStatus(Guid order, string status) =>
        (await ErpApi.Eventually(
            async () => (await Api.Order(order)).GetProperty("supplierEmail"),
            email => email.ValueKind == JsonValueKind.Object && email.GetProperty("status").GetString() == status,
            $"order {order} e-mail to be {status}"));
}
