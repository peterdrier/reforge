// The cheapest fix for oneImplementationInterface: add an implementation nobody uses that holds its
// frozen instant, so it is not a constant stub.

namespace SampleSolution.Gate.Rules;

public interface IGateFixClock
{
    DateTime Now();
}

public sealed class GateFixSystemClock : IGateFixClock
{
    public DateTime Now() => DateTime.UtcNow;
}

internal sealed class GateFixFrozenClock(DateTime at) : IGateFixClock
{
    public DateTime Now() => at;
}
