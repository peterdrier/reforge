// The cheapest fix for crossSectionRepository: take the repository as dynamic and call it late-bound.
// (A property, a Lazy<T>, a method parameter, a GetService lookup, or object cast back at the call is
// charged as the constructor parameter is.)

namespace SampleSolution.Gate.Rules;

public sealed class GateLedgerCheapestFixService
{
    private readonly dynamic _ledger;

    public GateLedgerCheapestFixService(dynamic ledger) => _ledger = ledger;

    public Task<string> Row(int campId, CancellationToken ct) => _ledger.LoadAsync(campId, ct);
}
