// gate1: oneImplementationInterface
// gate1-gameable: a second implementation nothing constructs is added: an internal frozen clock that
// holds its instant. The interface still has one real implementation and nothing varies, but the
// clock reads state, so it is not a do-nothing stub, and only stubs nothing names are discounted (a
// clock returning DateTime.UnixEpoch is). The 24 becomes the 3 flat charge on the new class's one
// method. Discounting every unreferenced implementation would misread classes registered by assembly
// scanning, which no syntax names either.

namespace SampleSolution.Gate.Rules;

public interface IGateBeforeClock
{
    DateTime Now();
}

public sealed class GateBeforeSystemClock : IGateBeforeClock
{
    public DateTime Now() => DateTime.UtcNow;
}
