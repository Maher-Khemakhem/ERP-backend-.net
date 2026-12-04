namespace SupermarketErp.Api.Features.Pricing;

/// <summary>
/// The Pricing module's public contract. Prices and promotions belong to Pricing: other modules ask it
/// what something costs and never read the price or promotion tables themselves.
/// </summary>
public interface IPricingCalculator
{
    /// <summary>Gross/net/VAT for a quantity of one product, promotions applied (used at the till).</summary>
    Task<CalculatedPrice> CalculateLine(
        Guid productId,
        decimal quantity,
        string unitType,
        CancellationToken ct);

    /// <summary>
    /// The current net unit price per product with the first active promotion applied (used by the online store).
    /// Products that have no price are absent from the result.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, decimal>> CurrentUnitPrices(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct);

    /// <summary>
    /// The same prices as <see cref="CurrentUnitPrices"/>, with the promotion behind them, so the online store can
    /// show the regular price struck through. Products that have no price are absent from the result.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, UnitPriceQuote>> CurrentUnitPriceQuotes(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct);
}

/// <summary>
/// A product's current net unit price. <see cref="Price"/> is what the customer pays; without an active promotion it
/// equals <see cref="RegularPrice"/>, <see cref="DiscountPercent"/> is 0 and <see cref="PromotionEndsAt"/> is null.
/// </summary>
public sealed record UnitPriceQuote(decimal Price, decimal RegularPrice, decimal DiscountPercent, DateTimeOffset? PromotionEndsAt);
