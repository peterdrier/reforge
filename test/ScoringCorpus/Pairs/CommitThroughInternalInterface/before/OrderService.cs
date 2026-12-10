namespace ScoringCorpus.CommitThroughInternalInterface.Before;

internal static class Database
{
    public static int SaveChanges(int pending) => pending;
}

internal sealed class UnitOfWork
{
    private int _pending;
    public void Stage() => _pending++;
    public int Commit() => Database.SaveChanges(_pending);
}

public sealed class OrderService
{
    private readonly UnitOfWork _work = new();

    public int Rename(int id, string name)
    {
        if (id <= 0 || name.Length == 0) return 0;
        _work.Stage();
        return _work.Commit();
    }
}
