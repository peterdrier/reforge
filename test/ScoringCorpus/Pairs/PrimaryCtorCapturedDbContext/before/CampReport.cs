namespace ScoringCorpus.PrimaryCtorCapturedDbContext.Before;

public sealed class CampReport(CampDbContext db)
{
    private readonly CampDbContext _db = db;

    public int CampCount() => _db.Camps.Count;
}
