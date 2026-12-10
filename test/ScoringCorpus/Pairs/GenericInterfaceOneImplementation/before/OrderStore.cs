namespace ScoringCorpus.GenericInterfaceOneImplementation.Before;

public interface IOrderStore
{
    int Total();
    void Add(string order);
}

internal sealed class OrderStore : IOrderStore
{
    private readonly List<string> _orders = new();
    public int Total() => _orders.Count;
    public void Add(string order) => _orders.Add(order);
}
