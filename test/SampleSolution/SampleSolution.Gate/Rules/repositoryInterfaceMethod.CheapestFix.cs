// The cheapest fix for repositoryInterfaceMethod: extract a base interface. The repository publishes
// exactly what it did; its own declaration is just empty now.

namespace SampleSolution.Gate.Rules;

public interface IGateCabinFixRepository : IGateCabinFixRepositoryBase
{
}

public interface IGateCabinFixRepositoryBase
{
    Task<string?> FindCabinAsync(int cabinId, CancellationToken ct);

    Task<IReadOnlyList<string>> ListCabinsAsync(int campId, CancellationToken ct);
}
