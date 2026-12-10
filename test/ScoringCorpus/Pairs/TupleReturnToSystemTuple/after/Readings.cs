namespace ScoringCorpus.TupleReturnToSystemTuple.After;

public sealed class Readings
{
    private readonly List<int> _values = new() { 3, 9, 4 };

    public Tuple<int, int> Range() => Tuple.Create(_values.Min(), _values.Max());
}
