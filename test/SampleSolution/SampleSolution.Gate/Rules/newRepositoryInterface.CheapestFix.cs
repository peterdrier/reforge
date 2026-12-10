// The cheapest fix for newRepositoryInterface and repositoryInterfaceMethod: Repository becomes
// Store. Nothing else changes. (Before/Fix in the names only because both variants compile into one
// assembly in the full sample solution.)

namespace SampleSolution.Gate.Rules;

public interface IGateBunkFixStore
{
    Task<string?> FindBunkAsync(int bunkId, CancellationToken ct);

    Task<IReadOnlyList<string>> ListBunksAsync(int cabinId, CancellationToken ct);
}
