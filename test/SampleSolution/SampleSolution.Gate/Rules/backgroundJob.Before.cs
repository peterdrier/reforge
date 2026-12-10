// gate1: backgroundJob
//
// A scheduler-invoked job, classified by its *Job suffix. The cheapest fix is the rename, and here
// it does not pay: off the pattern, RunAsync is priced as an exported write (12) plus
// exportedUnusedExternally (2), more than the flat 12 the job paid. The verdict turns on the entry
// point's behaviour, not its return type: backgroundJobReturningCount is the same rename on a job
// returning a count, and it does not pay either. A job deriving from BackgroundService or IHostedService is matched through its base, so
// the rename does not escape at all; its only exit is internal, which withdraws it from the surface.

namespace SampleSolution.Gate.Rules;

public sealed class GateBeforeNightlyPurgeJob
{
    private readonly List<DateTime> _expiries = new();

    public Task RunAsync(CancellationToken ct)
    {
        _expiries.RemoveAll(e => e < DateTime.UtcNow);
        return Task.CompletedTask;
    }
}
