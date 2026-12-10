// gate1: oneImplementationInterface
// gate1-gameable: a second implementation nothing constructs is added: an internal frozen clock in
// production code. The interface still has one real implementation and nothing varies, but the
// rule counts implementing classes, internal ones included, so the 24 becomes the 3 flat charge on
// the new class's one method.

namespace SampleSolution.Gate.Rules;

public interface IGateBeforeClock
{
    DateTime Now();
}

public sealed class GateBeforeSystemClock : IGateBeforeClock
{
    public DateTime Now() => DateTime.UtcNow;
}
