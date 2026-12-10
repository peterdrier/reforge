namespace ScoringCorpus.PrimaryCtorCapturedDbContext.After;

public sealed class CampReport(CampDbContext db)
{
    public int CampCount() => db.Camps.Count;
}
