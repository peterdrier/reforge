// The cheapest fix for writeCapableInterfaceUsedReadOnly: inject through a property.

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
    public IGateMenuFixService Menus { get; set; } = default!;

    public Task<string?> TodayAsync(CancellationToken ct) => Menus.GetMenuAsync(DateTime.UtcNow.DayOfYear, ct);
}
