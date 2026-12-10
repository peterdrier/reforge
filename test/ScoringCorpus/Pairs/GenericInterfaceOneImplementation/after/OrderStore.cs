namespace ScoringCorpus.GenericInterfaceOneImplementation.After;

public interface IStore<T>
{
    int Total();
    void Add(T order);
}

internal sealed class OrderStore : IStore<string>
{
    private readonly List<string> _orders = new();
    public int Total() => _orders.Count;
    public void Add(string order) => _orders.Add(order);
}
