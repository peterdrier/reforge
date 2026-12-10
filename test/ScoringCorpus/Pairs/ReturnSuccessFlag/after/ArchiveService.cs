namespace ScoringCorpus.ReturnSuccessFlag.After;

public sealed class ArchiveService
{
    private readonly HashSet<int> _archived = new();

    public bool Archive(int id)
    {
        if (id > 0) _archived.Add(id);
        return true;
    }

    public int ArchivedCount() => _archived.Count;
}
