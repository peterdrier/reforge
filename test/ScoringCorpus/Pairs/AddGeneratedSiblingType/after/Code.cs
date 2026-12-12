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

[System.CodeDom.Compiler.GeneratedCode("fixtures", "1")]
public sealed class GeneratedMeter
{
    public int Read(Meter meter) => meter.Read();
}
