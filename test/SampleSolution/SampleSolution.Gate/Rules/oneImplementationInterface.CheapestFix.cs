// The cheapest fix for oneImplementationInterface: add an implementation nobody uses.

namespace SampleSolution.Gate.Rules;

public interface IGateFixClock
{
    DateTime Now();
}

public sealed class GateFixSystemClock : IGateFixClock
{
    public DateTime Now() => DateTime.UtcNow;
}

internal sealed class GateFixFrozenClock : IGateFixClock
{
    public DateTime Now() => DateTime.UnixEpoch;
}
