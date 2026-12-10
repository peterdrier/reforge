namespace ScoringCorpus.ReadSelectorOnTypeParameter.After;

public sealed record Order(int Id);
public sealed record Shift(int Id);
public sealed record Camp(int Id);

public sealed class Inventory
{
    private readonly List<Order> _orders = new();
    private readonly List<Shift> _shifts = new();
    private readonly List<Camp> _camps = new();

    public int CountOf<T>()
    {
        if (typeof(T) == typeof(Order)) return _orders.Count;
        if (typeof(T) == typeof(Shift)) return _shifts.Count;
        if (typeof(T) == typeof(Camp)) return _camps.Count;
        throw new ArgumentException(typeof(T).Name);
    }
}
