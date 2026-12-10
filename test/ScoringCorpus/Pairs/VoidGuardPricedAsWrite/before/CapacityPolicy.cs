namespace ScoringCorpus.VoidGuardPricedAsWrite.Before;

public sealed class CapacityPolicy
{
    private readonly Dictionary<int, int> _capacity = new() { [1] = 40, [2] = 12 };

    public bool CanBook(int campId, int party)
    {
        if (party <= 0 || party > _capacity.GetValueOrDefault(campId)) return false;
        return true;
    }
}
