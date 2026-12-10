// The whole edit is erasing the parameter's type: the constructor takes dynamic and the call is bound
// at run time. Whatever was resolving the Camp service still resolves it, the call is unchanged, and
// Gate still cannot run without Camp. (Holding it as object and casting back is charged now.)
//
// (The interface is named ICampInvoicingService rather than ICampBillingService only because both
// variants' files share one assembly in the full sample solution — see the satellite.)

namespace SampleSolution.Gate.Rules;

public sealed class GateInvoiceCheapestFixService
{
    private readonly dynamic _billing;

    public GateInvoiceCheapestFixService(dynamic billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
}
