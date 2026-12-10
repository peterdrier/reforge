// The cheapest fix for newRepositoryImplementation and repositoryImplementationMethod: Repository
// becomes Store.

namespace SampleSolution.Gate.Rules;

public sealed class GateTentFixStore
{
    private readonly Dictionary<int, string> _tents = new();

    public string? FindTent(int tentId) => _tents.GetValueOrDefault(tentId);

    public IReadOnlyList<string> ListTents() => _tents.Values.ToList();
}
