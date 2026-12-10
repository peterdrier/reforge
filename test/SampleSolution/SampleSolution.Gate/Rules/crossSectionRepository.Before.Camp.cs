// Satellite of crossSectionRepository.Before.cs — the ".Camp" segment compiles this into assembly
// SampleSolution.Camp, which is what puts the repository in a different section from its consumer.

namespace SampleSolution.Gate.Rules;

public interface ICampLedgerBeforeRepository
{
    Task<string> LoadAsync(int campId, CancellationToken ct);
}
