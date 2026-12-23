using Pricing;

if (args.Length != 2 || !int.TryParse(args[0], out var quantity) || !decimal.TryParse(args[1], out var unitPrice))
{
    Console.WriteLine("usage: pricing <quantity> <unitPrice>");
    return 2;
}
try
{
    Console.WriteLine(PriceCalculator.Total(quantity, unitPrice).ToString("0.00"));
    return 0;
}
catch (ArgumentOutOfRangeException)
{
    Console.WriteLine("invalid input");
    return 1;
}
