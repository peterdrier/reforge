namespace ScoringCorpus.ReadMethodToProperty.Before;

public sealed class Roster
{
    private readonly List<string> _names = new();

    public void Add(string name) => _names.Add(name);
    public int Size() => _names.Count;
    public string Newest() => _names.Count == 0 ? "" : _names[^1];
}
