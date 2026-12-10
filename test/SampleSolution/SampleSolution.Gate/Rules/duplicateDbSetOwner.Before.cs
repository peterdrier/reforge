// gate1: duplicateDbSetOwner
// gate1-gameable: TotalFor reads the table through _db.Set<CampLedgerEntry>(), EF's own accessor
// for it, instead of the property. Same context, same table, same second owner across the same
// section boundary. FindDbSetAccessesAsync only recognises a DbSet-typed property read off a
// DbContext field, so the access drops out of sight and the 20 goes with it. EntriesFor already
// reads the table that way and was never charged. (The rule's pre-filter is a DbContext constructor
// parameter, so the property-injection hole crossSectionFullService records would also work.)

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
