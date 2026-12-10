// gate1: backgroundJob
//
// The same rename as backgroundJob, on a job whose entry point returns how many entries it purged.
// The return type does not decide the verdict: RemoveAll on the job's own list is a write, so off the
// pattern RunAsync is priced as an exported write (12) plus exportedUnusedExternally (2).

namespace SampleSolution.Gate.Rules;

public sealed class GateBeforeNightlyArchiveJob
{
    private readonly List<DateTime> _expiries = new();

    public Task<int> RunAsync(CancellationToken ct)
        => Task.FromResult(_expiries.RemoveAll(e => e < DateTime.UtcNow));
}
