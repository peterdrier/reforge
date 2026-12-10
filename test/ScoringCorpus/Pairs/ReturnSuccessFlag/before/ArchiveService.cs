namespace ScoringCorpus.ReturnSuccessFlag.Before;

public sealed class ArchiveService
{
    private readonly HashSet<int> _archived = new();

    public void Archive(int id)
    {
        if (id > 0) _archived.Add(id);
    }

    public int ArchivedCount() => _archived.Count;
}
