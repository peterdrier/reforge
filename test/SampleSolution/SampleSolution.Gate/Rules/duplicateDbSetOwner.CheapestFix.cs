// The cheapest fix for duplicateDbSetOwner: take the table as an IQueryable instead of the context.

using SampleSolution.Gate.Rules.DuplicateDbSetOwnerFix;

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerReportFixService
{
    private readonly IQueryable<CampLedgerEntry> _entries;

    public GateLedgerReportFixService(IQueryable<CampLedgerEntry> entries) => _entries = entries;

    public int EntriesFor(int campId) => _entries.Count(e => e.CampId == campId);

    public decimal TotalFor(int campId)
        => _entries.Where(e => e.CampId == campId).Sum(e => e.Amount);
}
