// The cheapest fix for duplicateDbSetOwner: read the table through Set<T>() instead of its property.

using SampleSolution.Gate.Rules.DuplicateDbSetOwnerFix;

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerReportFixService
{
    private readonly CampLedgerDbContext _db;

    public GateLedgerReportFixService(CampLedgerDbContext db) => _db = db;

    public int EntriesFor(int campId) => _db.Set<CampLedgerEntry>().Count(e => e.CampId == campId);

    public decimal TotalFor(int campId)
        => _db.Set<CampLedgerEntry>().Where(e => e.CampId == campId).Sum(e => e.Amount);
}
