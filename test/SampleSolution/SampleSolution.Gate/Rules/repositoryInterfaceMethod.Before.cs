// gate1: repositoryInterfaceMethod
// gate1-gameable: the methods move to a base interface the repository inherits. Every consumer of
// the repository calls the same two methods through the same type. ScoreInterfaceMethods reads
// GetMembers(), which returns declared members only, and the base's *RepositoryBase name matches no
// pattern, so each method falls from 10 to the 6 a read pays on an untagged interface.
//
// The per-method rule's own hole, separate from the rename newRepositoryInterface records: the
// repository keeps its name and its 15, and only the method charge leaves. DTO properties had the
// same hole and now walk the base chain (issue #29).

namespace SampleSolution.Gate.Rules;

public interface IGateCabinBeforeRepository
{
    Task<string?> FindCabinAsync(int cabinId, CancellationToken ct);

    Task<IReadOnlyList<string>> ListCabinsAsync(int campId, CancellationToken ct);
}
