// gate1: crossSectionFullService
// gate1-gameable: the dependency is held as dynamic and called late-bound. Same dependency, same
// assembly reference, same calls, same section boundary crossed — the dependency rules read the types
// a class declares, looks up, casts to or tests for, and a dynamic call names none of them, so the
// coupling goes invisible and the 24 is gone. No syntax names the service any more; only the project
// reference it no longer uses could price it, and the harness compiles variants without csproj files.
//
// The design is worse afterwards, not merely no better. The constructor stops saying what the object
// needs, the compiler stops checking the call, and a wrong registration fails at run time instead of
// at construction. Nothing was decoupled; the dependency stopped being declared.
//
// Moving the injection point is no longer a way out: a settable or required property, a field, a
// method parameter, a GetService lookup, a Lazy<T>, Func<T> or IEnumerable<T> wrapper, and object
// cast back or type-tested at the call are all charged as the constructor parameter is.
// crossSectionRepository records the same hole at 75.

namespace SampleSolution.Gate.Rules;

public sealed class GateInvoiceBeforeService
{
    private readonly ICampBillingService _billing;

    public GateInvoiceBeforeService(ICampBillingService billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
}
