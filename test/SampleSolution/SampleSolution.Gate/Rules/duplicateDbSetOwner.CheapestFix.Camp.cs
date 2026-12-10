// Satellite of duplicateDbSetOwner.CheapestFix.cs — the Before's satellite in another namespace.

namespace SampleSolution.Gate.Rules.DuplicateDbSetOwnerFix;

public class DbSet<T> : List<T> where T : class
{
}

public abstract class DbContext
{
    private readonly Dictionary<Type, object> _sets = new();

    public DbSet<T> Set<T>() where T : class
    {
        if (!_sets.TryGetValue(typeof(T), out var set))
            _sets[typeof(T)] = set = new DbSet<T>();
        return (DbSet<T>)set;
    }
}

public sealed class CampLedgerEntry
{
    public int CampId { get; set; }
    public decimal Amount { get; set; }
}

public sealed class CampLedgerDbContext : DbContext
{
    public DbSet<CampLedgerEntry> GateCampLedgerEntries => Set<CampLedgerEntry>();
}
