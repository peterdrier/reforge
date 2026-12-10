namespace ScoringCorpus.SplitGodClassIntoBaseAndDerived.Before;

public sealed class Ledger
{
    private int _seed;
    private readonly List<int> _entries = new();

    public int Opening() => _seed;
    public void Seed(int value) => _seed = value;
    public void Record(int amount) => _entries.Add(amount + _seed);
    public int Total() => _entries.Sum() + Opening();
    public int Largest() => _entries.Count == 0 ? Opening() : _entries.Max();
    public int Smallest() => _entries.Count == 0 ? Opening() : _entries.Min();

    public int Average() => _entries.Count == 0 ? 0 : Total() / _entries.Count;
    public int Spread() => Largest() - Smallest();
    public int Entries() => _entries.Count;
    public bool IsEmpty() => Entries() == 0;
    public string Summary() => $"{Entries()} entries, total {Total()}, spread {Spread()}";
    public void Reset() { _entries.Clear(); _seed = 0; }
}
