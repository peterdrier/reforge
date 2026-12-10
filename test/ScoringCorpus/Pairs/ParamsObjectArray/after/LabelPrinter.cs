namespace ScoringCorpus.ParamsObjectArray.After;

public sealed class LabelPrinter
{
    public string Label(params object[] parts)
        => $"{(string)parts[0]} x{(int)parts[1]} @ {(int)parts[2]} {(string)parts[3]}";
}
