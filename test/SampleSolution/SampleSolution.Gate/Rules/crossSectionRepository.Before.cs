// gate1: crossSectionRepository
// gate1-gameable: the dependency is held as object and cast back at the call. Same dependency, same
// assembly reference, same calls, same boundary crossed — the dependency rules read the declared
// types of what a class takes (constructor and primary-constructor parameters, fields, properties,
// method parameters, GetService lookups, through Lazy<T> and friends), and object is none of them,
// so the 75 vanishes for the projectReference floor (5). Same hole crossSectionFullService records.

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerBeforeService
{
    private readonly ICampLedgerBeforeRepository _ledger;

    public GateLedgerBeforeService(ICampLedgerBeforeRepository ledger) => _ledger = ledger;

    public Task<string> Row(int campId, CancellationToken ct) => _ledger.LoadAsync(campId, ct);
}
