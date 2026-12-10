namespace ScoringCorpus.ReadSelectorOnTypeParameter.Before;

public sealed record Order(int Id);
public sealed record Shift(int Id);
public sealed record Camp(int Id);

public sealed class Inventory
{
    private readonly List<Order> _orders = new();
    private readonly List<Shift> _shifts = new();
    private readonly List<Camp> _camps = new();

    public int OrderCount() => _orders.Count;
    public int ShiftCount() => _shifts.Count;
    public int CampCount() => _camps.Count;
}
