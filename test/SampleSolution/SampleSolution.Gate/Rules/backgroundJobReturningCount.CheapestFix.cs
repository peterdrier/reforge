// The cheapest fix for backgroundJob: drop the Job suffix.

namespace SampleSolution.Gate.Rules;

public sealed class GateFixNightlyArchive
{
    private readonly List<DateTime> _expiries = new();

    public Task<int> RunAsync(CancellationToken ct)
        => Task.FromResult(_expiries.RemoveAll(e => e < DateTime.UtcNow));
}
