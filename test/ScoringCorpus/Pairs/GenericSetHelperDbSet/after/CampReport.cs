namespace ScoringCorpus.GenericSetHelperDbSet.After;

public sealed class CampReport
{
    private readonly CampDbContext _db;

    public CampReport(CampDbContext db) => _db = db;

    public int CampCount() => Table<CampRow>().Count;
    public int FirstId() => Table<CampRow>().FirstOrDefault()?.Id ?? 0;

    private DbSet<T> Table<T>() => _db.Set<T>();
}
