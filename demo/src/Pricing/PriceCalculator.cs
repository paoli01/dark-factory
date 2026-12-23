namespace Pricing;

public static class PriceCalculator
{
    public static decimal Total(int quantity, decimal unitPrice)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        ArgumentOutOfRangeException.ThrowIfNegative(unitPrice);
        return Math.Round(quantity * unitPrice, 2, MidpointRounding.AwayFromZero);
    }
}
