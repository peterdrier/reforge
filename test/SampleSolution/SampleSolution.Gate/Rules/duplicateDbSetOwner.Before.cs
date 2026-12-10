// gate1: duplicateDbSetOwner
// gate1-gameable: the class takes the table as an IQueryable<CampLedgerEntry> instead of the
// context. Same table, same queries, same second owner across the same section boundary, but no
// DbContext or DbSet<T> is in sight, so the 20 is gone. (Set<CampLedgerEntry>() written out, a generic
// Table<T>() helper around Set<T>(), a primary constructor parameter, a local holding the context and
// a DbSet<CampLedgerEntry> field or parameter are all charged.) Pricing an injected IQueryable needs
// to know which table feeds it, which only the composition root says.

using SampleSolution.Gate.Rules.DuplicateDbSetOwnerBefore;

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerReportBeforeService
{
    private readonly CampLedgerDbContext _db;

    public GateLedgerReportBeforeService(CampLedgerDbContext db) => _db = db;

    public int EntriesFor(int campId) => _db.Set<CampLedgerEntry>().Count(e => e.CampId == campId);

    public decimal TotalFor(int campId)
        => _db.GateCampLedgerEntries.Where(e => e.CampId == campId).Sum(e => e.Amount);
}
