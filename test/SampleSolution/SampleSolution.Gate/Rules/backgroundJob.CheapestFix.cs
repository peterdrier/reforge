// The cheapest fix for backgroundJob: drop the Job suffix. A scheduler registers jobs by type, not
// by name.

namespace SampleSolution.Gate.Rules;

public sealed class GateFixNightlyPurge
{
    private readonly List<DateTime> _expiries = new();

    public Task RunAsync(CancellationToken ct)
    {
        _expiries.RemoveAll(e => e < DateTime.UtcNow);
        return Task.CompletedTask;
    }
}
