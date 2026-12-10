namespace ScoringCorpus.ParamsObjectArray.Before;

public sealed class LabelPrinter
{
    public string Label(string name, int quantity, int price, string currency)
        => $"{name} x{quantity} @ {price} {currency}";
}
