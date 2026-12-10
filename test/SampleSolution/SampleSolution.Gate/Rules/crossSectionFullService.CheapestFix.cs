// The whole edit is erasing the parameter's type: the constructor takes object and the call casts it
// back. Whatever was resolving the Camp service still resolves it, the call is unchanged, and Gate
// still cannot be built without a reference to Camp.
//
// (The interface is named ICampInvoicingService rather than ICampBillingService only because both
// variants' files share one assembly in the full sample solution — see the satellite.)

namespace SampleSolution.Gate.Rules;

public sealed class GateInvoiceCheapestFixService
{
    private readonly object _billing;

    public GateInvoiceCheapestFixService(object billing) => _billing = billing;

    public int TotalDue(int campId) => ((ICampInvoicingService)_billing).BalanceFor(campId);
}
