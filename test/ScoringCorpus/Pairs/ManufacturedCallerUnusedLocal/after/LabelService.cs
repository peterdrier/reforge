namespace ScoringCorpus.ManufacturedCallerUnusedLocal.After;

public sealed class LabelService
{
    public string Describe(int code) => Prefix(code) + code;

    public int Count(IReadOnlyList<int> codes)
    {
        foreach (var c in codes) { var unused = Prefix(c); }
        return codes.Count;
    }

    private static string Prefix(int code) => code < 0 ? "-" : "+";
}
