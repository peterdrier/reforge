// The cheapest fix for controllerAction on a POCO controller: extract a base class.

namespace SampleSolution.Gate.Rules;

public sealed class GateLodgeFixController : GateLodgeFixControllerBase
{
}

public abstract class GateLodgeFixControllerBase
{
    private readonly Dictionary<int, string> _lodges = new();

    public string? GetLodge(int lodgeId) => _lodges.GetValueOrDefault(lodgeId);

    public IReadOnlyList<string> ListLodges() => _lodges.Values.ToList();
}
