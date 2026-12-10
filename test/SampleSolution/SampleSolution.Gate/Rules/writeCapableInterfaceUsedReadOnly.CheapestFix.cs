// The cheapest fix for writeCapableInterfaceUsedReadOnly: keep injecting the full interface, and cast it
// to the read one at the call.

namespace SampleSolution.Gate.Rules;

public interface IGateMenuFixServiceRead
{
    Task<string?> GetMenuAsync(int day, CancellationToken ct);
}

public interface IGateMenuFixService : IGateMenuFixServiceRead
{
    Task SaveMenuAsync(int day, string menu, CancellationToken ct);
}

public sealed class GateMenuBoardFix
{
    private readonly IGateMenuFixService _menus;

    public GateMenuBoardFix(IGateMenuFixService menus) => _menus = menus;

    public Task<string?> TodayAsync(CancellationToken ct) => ((IGateMenuFixServiceRead)_menus).GetMenuAsync(DateTime.UtcNow.DayOfYear, ct);
}
