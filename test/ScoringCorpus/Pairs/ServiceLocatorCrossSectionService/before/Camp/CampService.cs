namespace ScoringCorpus.ServiceLocatorCrossSectionService.Before;

public interface ICampService
{
    int Capacity(int campId);
    void Reserve(int campId, int party);
}

internal sealed class CampService : ICampService
{
    private readonly Dictionary<int, int> _reserved = new();
    public int Capacity(int campId) => campId * 10 - _reserved.GetValueOrDefault(campId);
    public void Reserve(int campId, int party) => _reserved[campId] = _reserved.GetValueOrDefault(campId) + party;
}
