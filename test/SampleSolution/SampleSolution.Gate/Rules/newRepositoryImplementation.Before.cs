// gate1: newRepositoryImplementation, repositoryImplementationMethod
// gate1-gameable: the class is renamed off the *Repository pattern. Same storage, same methods, same
// callers; the 15 for the type goes, and each public method falls from 10 to the 6 a read pays on an
// untagged class. The class-side twin of newRepositoryInterface.

namespace SampleSolution.Gate.Rules;

public sealed class GateTentBeforeRepository
{
    private readonly Dictionary<int, string> _tents = new();

    public string? FindTent(int tentId) => _tents.GetValueOrDefault(tentId);

    public IReadOnlyList<string> ListTents() => _tents.Values.ToList();
}
