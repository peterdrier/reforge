namespace ScoringCorpus.LazyCrossSectionRepository.After;

public interface ICampRepository
{
    int Capacity(int campId);
}

internal sealed class CampRepository : ICampRepository
{
    public int Capacity(int campId) => campId * 10;
}
