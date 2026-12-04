using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using SupermarketErp.Api.Features.Inventory;
using SupermarketErp.Api.Infrastructure;

namespace SupermarketErp.Api.Features.Procurement;

/// <summary>
/// E-mails a placed purchase order to its supplier. Runs in the background from the outbox, so placing an order
/// never waits for (or fails because of) the mail server.
///
/// Every outcome is recorded on the order and shown in the ERP: sent (to whom, when) or not sent (why: no
/// address, mail not configured, server unreachable...). A failure is not retried automatically; the user fixes
/// the cause and clicks "Renvoyer". Idempotence: an event only sends if its request is still the order's latest
/// unanswered one. The one gap is a crash between the SMTP send and the commit, which can send the mail twice.
/// </summary>
public sealed class PurchaseOrderEmailHandler(
    IProcurementRepository repository,
    IInventoryStock inventory,
    IEmailSender email,
    ILogger<PurchaseOrderEmailHandler> logger) : OutboxHandler<PurchaseOrderEmailRequestedEvent>(EventName)
{
    public const string EventName = "PurchaseOrderEmailRequested";

    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    protected override async Task Handle(PurchaseOrderEmailRequestedEvent @event, CancellationToken ct)
    {
        var order = await repository.FindOrder(@event.PurchaseOrderId, ct);
        if (order is null || !order.AwaitsSupplierEmail(@event.RequestedAt)) return;

        if (order.Status == PurchaseOrderStatus.Cancelled)
        {
            order.RecordSupplierEmailNotSent(null, "La commande a été annulée avant l'envoi.");
            return;
        }

        var supplier = await repository.FindSupplier(order.SupplierId, ct);
        if (supplier is null)
        {
            order.RecordSupplierEmailNotSent(null, "Fournisseur introuvable.");
            return;
        }

        var to = supplier.ContactEmail?.Trim();
        if (string.IsNullOrEmpty(to))
        {
            order.RecordSupplierEmailNotSent(null, "Le fournisseur n'a pas d'adresse e-mail.");
            return;
        }
        if (!MailAddress.TryCreate(to, out _))
        {
            order.RecordSupplierEmailNotSent(to, $"Adresse e-mail du fournisseur invalide : {to}");
            return;
        }
        if (!email.IsConfigured)
        {
            order.RecordSupplierEmailNotSent(to, "L'envoi d'e-mails n'est pas configuré sur le serveur (SMTP_HOST).");
            return;
        }

        var products = await inventory.FindProducts(order.Lines.Select(x => x.ProductId).Distinct().ToArray(), ct);
        try
        {
            await email.Send(Compose(order, supplier, to, products), ct);
        }
        catch (Exception exception) when (exception is SmtpException or IOException or OperationCanceledException
                                          or InvalidOperationException or FormatException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Purchase order {OrderId} could not be e-mailed to {To}", order.Id, to);
            order.RecordSupplierEmailNotSent(to, $"Le serveur d'e-mail a refusé ou n'a pas pu envoyer le message : {exception.Message}");
            return;
        }

        order.RecordSupplierEmailSent(to, DateTimeOffset.UtcNow);
        logger.LogInformation("Purchase order {OrderId} e-mailed to {To}", order.Id, to);
    }

    /// <summary>The order number shown everywhere in the ERP: the first 8 characters of its id.</summary>
    public static string OrderNumber(Guid id) => id.ToString("N")[..8].ToUpperInvariant();

    internal static EmailMessage Compose(PurchaseOrderEntity order, SupplierEntity supplier, string to,
        IReadOnlyDictionary<Guid, ProductInfo> products)
    {
        var number = OrderNumber(order.Id);
        var date = (order.SupplierEmailRequestedAt ?? DateTimeOffset.UtcNow).ToString("dd/MM/yyyy", French);
        var lines = order.Lines
            .Select(line =>
            {
                products.TryGetValue(line.ProductId, out var product);
                var each = line.UnitName == "EACH";
                return new
                {
                    Name = product?.Name ?? "Produit " + line.ProductId.ToString("N")[..8],
                    Sku = product?.Sku ?? "",
                    Quantity = line.Quantity.ToString(each ? "0" : "0.000", French) + (each ? "" : " kg"),
                    UnitCost = Money(line.UnitCost),
                    Total = Money(decimal.Round(line.Quantity * line.UnitCost, 3, MidpointRounding.AwayFromZero))
                };
            })
            .OrderBy(x => x.Name, StringComparer.Create(French, ignoreCase: true))
            .ToList();
        var total = Money(order.TotalCost);
        var subject = $"Bon de commande #{number} du {date}";

        var text = new StringBuilder()
            .AppendLine($"Bonjour {supplier.Name},")
            .AppendLine()
            .AppendLine($"Veuillez trouver ci-dessous notre bon de commande #{number} du {date}.")
            .AppendLine();
        foreach (var line in lines)
            text.AppendLine($"- {line.Name}{(line.Sku.Length > 0 ? $" (réf. {line.Sku})" : "")} : {line.Quantity} x {line.UnitCost} HT = {line.Total} HT");
        text.AppendLine()
            .AppendLine($"Total HT : {total}")
            .AppendLine()
            .AppendLine("Merci de nous confirmer la date de livraison en répondant à ce message.")
            .AppendLine("Lors de la livraison, merci de rappeler le numéro de commande sur le bon de livraison.")
            .AppendLine()
            .AppendLine("Cordialement,")
            .AppendLine("Le service achats");

        var rows = new StringBuilder();
        foreach (var line in lines)
            rows.Append($"""
                <tr>
                  <td style="padding:8px;border-bottom:1px solid #e5e7eb">{H(line.Name)}<br><span style="color:#6b7280;font-size:12px">{H(line.Sku)}</span></td>
                  <td style="padding:8px;border-bottom:1px solid #e5e7eb;text-align:right;white-space:nowrap">{H(line.Quantity)}</td>
                  <td style="padding:8px;border-bottom:1px solid #e5e7eb;text-align:right;white-space:nowrap">{H(line.UnitCost)}</td>
                  <td style="padding:8px;border-bottom:1px solid #e5e7eb;text-align:right;white-space:nowrap">{H(line.Total)}</td>
                </tr>
                """);

        var html = $"""
            <!DOCTYPE html>
            <html lang="fr"><body style="margin:0;padding:24px;background:#f3f4f6;font-family:Segoe UI,Arial,sans-serif;color:#111827">
              <div style="max-width:640px;margin:0 auto;background:#ffffff;border-radius:8px;padding:24px">
                <h1 style="margin:0 0 4px;font-size:20px">Bon de commande #{number}</h1>
                <p style="margin:0 0 20px;color:#6b7280">Du {date} · Fournisseur : {H(supplier.Name)}</p>
                <p>Bonjour {H(supplier.Name)},</p>
                <p>Veuillez trouver ci-dessous notre commande. Merci de nous confirmer la date de livraison en répondant à ce message.</p>
                <table style="width:100%;border-collapse:collapse;font-size:14px;margin:16px 0">
                  <thead>
                    <tr style="background:#f9fafb;text-align:left">
                      <th style="padding:8px">Produit</th>
                      <th style="padding:8px;text-align:right">Quantité</th>
                      <th style="padding:8px;text-align:right">Prix unitaire HT</th>
                      <th style="padding:8px;text-align:right">Total HT</th>
                    </tr>
                  </thead>
                  <tbody>{rows}</tbody>
                  <tfoot>
                    <tr><td colspan="3" style="padding:12px 8px;text-align:right;font-weight:600">Total HT</td>
                        <td style="padding:12px 8px;text-align:right;font-weight:600;white-space:nowrap">{H(total)}</td></tr>
                  </tfoot>
                </table>
                <p style="color:#6b7280;font-size:13px">Merci de rappeler le numéro de commande #{number} sur le bon de livraison.</p>
                <p>Cordialement,<br>Le service achats</p>
              </div>
            </body></html>
            """;

        return new EmailMessage(to, subject, text.ToString(), html);
    }

    private static string Money(decimal value) => value.ToString("N3", French) + " TND";

    private static string H(string value) => WebUtility.HtmlEncode(value);
}
