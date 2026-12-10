namespace ScoringCorpus.HelperIntoPrivateNestedClass.Before;

public sealed class Pricing
{
    public int Quote(int quantity, int unit) => Discount(quantity) * unit;

    private static int Discount(int quantity) => quantity > 10 ? quantity - 1 : quantity;
}
