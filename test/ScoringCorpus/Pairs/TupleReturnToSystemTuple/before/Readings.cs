namespace ScoringCorpus.TupleReturnToSystemTuple.Before;

public sealed class Readings
{
    private readonly List<int> _values = new() { 3, 9, 4 };

    public (int Low, int High) Range() => (_values.Min(), _values.Max());
}
