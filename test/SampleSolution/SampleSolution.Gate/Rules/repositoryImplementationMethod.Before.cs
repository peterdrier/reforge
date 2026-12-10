// gate1: repositoryImplementationMethod
// gate1-gameable: the public methods move to an abstract base class the repository derives from.
// Callers see the same methods on the same type. ScorePublicMethods reads GetMembers(), declared
// members only, so each method falls from 10 to the 6 a read pays on the untagged base. The
// class-side twin of repositoryInterfaceMethod.

namespace SampleSolution.Gate.Rules;

public sealed class GateYurtBeforeRepository
{
    private readonly Dictionary<int, string> _yurts = new();

    public string? FindYurt(int yurtId) => _yurts.GetValueOrDefault(yurtId);

    public IReadOnlyList<string> ListYurts() => _yurts.Values.ToList();
}
