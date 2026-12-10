namespace ScoringCorpus.VoidGuardPricedAsWrite.After;

public sealed class CapacityPolicy
{
    private readonly Dictionary<int, int> _capacity = new() { [1] = 40, [2] = 12 };

    public void EnsureCanBook(int campId, int party)
    {
        if (party <= 0 || party > _capacity.GetValueOrDefault(campId)) throw new InvalidOperationException("full");
    }
}
