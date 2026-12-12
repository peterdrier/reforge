namespace ScoringCorpus.AddGeneratedSiblingType;

public sealed class Meter
{
    private int _value;

    public int Read() => _value;

    public int Count(bool increment)
    {
        if (increment) _value++;
        return _value;
    }
}
