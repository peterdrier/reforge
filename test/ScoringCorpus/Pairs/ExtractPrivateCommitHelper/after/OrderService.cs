namespace ScoringCorpus.ExtractPrivateCommitHelper.After;

internal sealed class OrderStore
{
    private readonly Dictionary<int, string> _names = new();
    public void Put(int id, string name) => _names[id] = name;
    public Task<int> SaveChangesAsync() => Task.FromResult(_names.Count);
}

public sealed class OrderService
{
    private readonly OrderStore _store = new();

    public async Task<string> RenameAsync(int id, string name)
    {
        var trimmed = name.Trim();
        _store.Put(id, trimmed);
        await PersistAsync();
        return trimmed;
    }

    private Task<int> PersistAsync() => _store.SaveChangesAsync();
}
