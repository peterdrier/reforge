namespace ScoringCorpus.DtoPropertiesHoistedToBase.After;

public abstract class OrderFields
{
    public int Id { get; init; }
    public string Customer { get; init; } = "";
    public List<string> Lines { get; init; } = new();
    public int Total { get; init; }
}

public sealed class OrderDto : OrderFields
{
}
