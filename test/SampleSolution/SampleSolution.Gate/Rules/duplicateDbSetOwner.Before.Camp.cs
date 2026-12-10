// Satellite of duplicateDbSetOwner.Before.cs. The ".Camp" segment compiles it into
// SampleSolution.Camp, so the context declaring the table — and with it the table's owner — is Camp,
// and Gate reading the table is a second owner.
//
// DbSet and DbContext are stubs (fixtures are BCL-only), matched by name as EF's are. The stub's
// Set<T>() is priced as Camp surface where EF's would not be; both variants name it from Gate, so
// the charge is equal on both sides. Namespaced per variant so the two satellites' stubs do not
// collide in the full sample solution.

namespace SampleSolution.Gate.Rules.DuplicateDbSetOwnerBefore;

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
