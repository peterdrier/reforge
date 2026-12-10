// The cheapest fix for repositoryImplementationMethod: extract a base class.

namespace SampleSolution.Gate.Rules;

public sealed class GateYurtFixRepository : GateYurtFixRepositoryBase
{
}

public abstract class GateYurtFixRepositoryBase
{
    private readonly Dictionary<int, string> _yurts = new();

    public string? FindYurt(int yurtId) => _yurts.GetValueOrDefault(yurtId);

    public IReadOnlyList<string> ListYurts() => _yurts.Values.ToList();
}
