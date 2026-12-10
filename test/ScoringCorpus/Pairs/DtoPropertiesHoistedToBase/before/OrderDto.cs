namespace ScoringCorpus.DtoPropertiesHoistedToBase.Before;

public sealed class OrderDto
{
    public int Id { get; init; }
    public string Customer { get; init; } = "";
    public List<string> Lines { get; init; } = new();
    public int Total { get; init; }
}
