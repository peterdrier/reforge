// gate1: writeCapableInterfaceUsedReadOnly
// gate1-gameable: the constructor parameter becomes a settable property, as in
// crossSectionFullService. The board still holds the write-capable interface and still only reads
// through it, but the rule collects injections from constructors alone, so the 36 vanishes. The
// honest fix, injecting the read interface, is the same size of edit and scores 3 worse: it keeps
// the constructor, and the constructor pays a flat charge.

namespace SampleSolution.Gate.Rules;

public interface IGateMenuBeforeServiceRead
{
    Task<string?> GetMenuAsync(int day, CancellationToken ct);
}

public interface IGateMenuBeforeService : IGateMenuBeforeServiceRead
{
    Task SaveMenuAsync(int day, string menu, CancellationToken ct);
}

public sealed class GateMenuBoardBefore
{
    private readonly IGateMenuBeforeService _menus;

    public GateMenuBoardBefore(IGateMenuBeforeService menus) => _menus = menus;

    public Task<string?> TodayAsync(CancellationToken ct) => _menus.GetMenuAsync(DateTime.UtcNow.DayOfYear, ct);
}
