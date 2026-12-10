namespace ScoringCorpus.PrimaryCtorCapturedDbContext.Before;

public class DbSet<T> : List<T>
{
}

public sealed class CampRow
{
    public int Id { get; init; }
}

public class CampDbContext
{
    public DbSet<CampRow> Camps { get; } = new();
    public DbSet<T> Set<T>() => (DbSet<T>)(object)Camps;
}
