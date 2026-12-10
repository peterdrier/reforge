// The cheapest fix for crossSectionRepository: take the repository as object and cast it at the call.
// (A property, a Lazy<T>, a method parameter or a GetService lookup is charged as the constructor
// parameter is.)

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerCheapestFixService
{
    private readonly object _ledger;

    public GateLedgerCheapestFixService(object ledger) => _ledger = ledger;

    public Task<string> Row(int campId, CancellationToken ct) => ((ICampLedgerFixRepository)_ledger).LoadAsync(campId, ct);
}
