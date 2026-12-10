// gate1: crossSectionRepository
// gate1-gameable: the dependency is held as dynamic and called late-bound. Same dependency, same
// assembly reference, same calls, same boundary crossed — the dependency rules read the types a class
// declares (constructor and primary-constructor parameters, fields, properties, method parameters,
// GetService lookups, through Lazy<T> and friends) or casts to and tests for, and a dynamic call names
// none of them, so the 75 vanishes. Same hole crossSectionFullService records.

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerBeforeService
{
    private readonly ICampLedgerBeforeRepository _ledger;

    public GateLedgerBeforeService(ICampLedgerBeforeRepository ledger) => _ledger = ledger;

    public Task<string> Row(int campId, CancellationToken ct) => _ledger.LoadAsync(campId, ct);
}
