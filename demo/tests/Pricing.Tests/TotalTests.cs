namespace Pricing.Tests;

public static class TotalTests
{
    [Test] public static void Multiplies_quantity_by_unit_price() => Check.Equal(29.97m, PriceCalculator.Total(3, 9.99m));
    [Test] public static void Rejects_zero_quantity() => Check.Throws<ArgumentOutOfRangeException>(() => PriceCalculator.Total(0, 1m));
}
