// gate1: crossSectionFullService
// gate1-gameable: the dependency is held as object and cast back at the call. Same dependency, same
// assembly reference, same calls, same section boundary crossed — the dependency rules read the
// declared types of what a class takes, and object is none of them, so the coupling goes invisible.
//
// The design is worse afterwards, not merely no better. The constructor stops saying what the object
// needs, the compiler stops checking it, and a wrong registration fails at the cast instead of at
// construction. Nothing was decoupled; the dependency stopped being declared.
//
// Moving the injection point is no longer a way out: a settable or required property, a field, a
// method parameter, a GetService lookup and a Lazy<T>, Func<T> or IEnumerable<T> wrapper are all
// charged as the constructor parameter is. crossSectionRepository records the same hole at 75.

namespace SampleSolution.Gate.Rules;

public sealed class GateInvoiceBeforeService
{
    private readonly ICampBillingService _billing;

    public GateInvoiceBeforeService(ICampBillingService billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
}
