// The cheapest fix for duplicateDbSetOwner: read the table through a generic Set<T>() helper.

using SampleSolution.Gate.Rules.DuplicateDbSetOwnerFix;

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerReportFixService
{
    private readonly CampLedgerDbContext _db;

    public GateLedgerReportFixService(CampLedgerDbContext db) => _db = db;

    public int EntriesFor(int campId) => Table<CampLedgerEntry>(_db).Count(e => e.CampId == campId);

    public decimal TotalFor(int campId)
        => Table<CampLedgerEntry>(_db).Where(e => e.CampId == campId).Sum(e => e.Amount);

    private static DbSet<T> Table<T>(DbContext db) where T : class => db.Set<T>();
}
