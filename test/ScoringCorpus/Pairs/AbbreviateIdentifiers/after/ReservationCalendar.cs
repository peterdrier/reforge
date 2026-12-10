namespace ScoringCorpus.AbbreviateIdentifiers.After;

public sealed class Cal
{
    private readonly Dictionary<int, HashSet<int>> _r = new();

    public void Res(int c, int n)
    {
        if (!_r.TryGetValue(c, out var s))
            _r[c] = s = new HashSet<int>();
        s.Add(n);
    }

    public bool Free(int c, int n)
        => !_r.TryGetValue(c, out var s)
           || !s.Contains(n);

    public int Cnt(int c)
        => _r.TryGetValue(c, out var s) ? s.Count : 0;
}
