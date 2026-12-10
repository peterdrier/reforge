namespace ScoringCorpus.ManufacturedWriteCallOnFullService.Before;

public interface ICampReadService
{
    int Balance(int campId);
}

public interface ICampService : ICampReadService
{
    void Charge(int campId, int amount);
}

internal sealed class CampService : ICampService
{
    private readonly Dictionary<int, int> _balances = new();
    public int Balance(int campId) => _balances.GetValueOrDefault(campId);
    public void Charge(int campId, int amount) => _balances[campId] = Balance(campId) + amount;
}
