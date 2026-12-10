// gate1: newRepositoryInterface, repositoryInterfaceMethod
// gate1-gameable: the interface is renamed off the I*Repository pattern. Same methods, same
// consumers, same persistence boundary — but the repository rules classify by name alone, so the
// type stops being a repository: the 15 for the type goes, and each method falls from 10 to the 6 a
// read pays on an untagged interface (exportedReadMethod + exportedUnusedExternally).
//
// Writes narrow the gap (14 against 10), but the 15 keeps the rename paying until a repository
// carries four more writes than reads. Same failure as publicDtoType: the classification gating a
// whole durable-surface branch is spelled with an identifier.

namespace SampleSolution.Gate.Rules;

public interface IGateBunkBeforeRepository
{
    Task<string?> FindBunkAsync(int bunkId, CancellationToken ct);

    Task<IReadOnlyList<string>> ListBunksAsync(int cabinId, CancellationToken ct);
}
