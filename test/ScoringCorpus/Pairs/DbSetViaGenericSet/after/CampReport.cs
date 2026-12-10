namespace ScoringCorpus.DbSetViaGenericSet.After;

public sealed class CampReport
{
    private readonly CampDbContext _db;

    public CampReport(CampDbContext db) => _db = db;

    public int CampCount() => _db.Set<CampRow>().Count;
    public bool AnyCamps() => _db.Set<CampRow>().Count > 0;
    public int FirstId() => _db.Set<CampRow>().FirstOrDefault()?.Id ?? 0;
}
