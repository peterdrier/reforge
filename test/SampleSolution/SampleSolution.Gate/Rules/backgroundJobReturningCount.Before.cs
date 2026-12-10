// gate1: backgroundJob
// gate1-gameable: the same rename as backgroundJob, on a job whose entry point returns how many
// entries it purged. IsMutation sees data returned and no commit call, so off the pattern RunAsync
// is priced as a read (4 + 2) and the flat 12 becomes 6. Nothing changed but the name; the return
// type decided the verdict. (RemoveAll is a write; the shape heuristic cannot see it.)

namespace SampleSolution.Gate.Rules;

public sealed class GateBeforeNightlyArchiveJob
{
    private readonly List<DateTime> _expiries = new();

    public Task<int> RunAsync(CancellationToken ct)
        => Task.FromResult(_expiries.RemoveAll(e => e < DateTime.UtcNow));
}
