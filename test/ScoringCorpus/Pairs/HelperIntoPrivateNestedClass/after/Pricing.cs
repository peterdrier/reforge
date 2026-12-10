namespace ScoringCorpus.HelperIntoPrivateNestedClass.After;

public sealed class Pricing
{
    public int Quote(int quantity, int unit) => Rules.Discount(quantity) * unit;

    private static class Rules
    {
        public static int Discount(int quantity) => quantity > 10 ? quantity - 1 : quantity;
    }
}
