// gate1: duplicateDbSetOwner
// gate1-gameable: both reads go through a generic helper, Table<T>(db) => db.Set<T>(). Same context,
// same table, same second owner across the same section boundary. Set<CampLedgerEntry>() maps to the
// context's property for the table, but Set<T>() on a type parameter names no table, so the access
// drops out of sight and the 20 goes for a flat 3. (Set<CampLedgerEntry>() written out, a primary
// constructor parameter or a local holding the context are all still charged.)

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
