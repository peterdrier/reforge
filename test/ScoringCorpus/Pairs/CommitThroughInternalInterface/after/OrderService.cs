namespace ScoringCorpus.CommitThroughInternalInterface.After;

internal static class Database
{
    public static int SaveChanges(int pending) => pending;
}

internal interface IUnitOfWork
{
    void Stage();
    int Commit();
}

internal sealed class UnitOfWork : IUnitOfWork
{
    private int _pending;
    public void Stage() => _pending++;
    public int Commit() => Database.SaveChanges(_pending);
}

public sealed class OrderService
{
    private readonly IUnitOfWork _work = new UnitOfWork();

    public int Rename(int id, string name)
    {
        if (id <= 0 || name.Length == 0) return 0;
        _work.Stage();
        return _work.Commit();
    }
}
