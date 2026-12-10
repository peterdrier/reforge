namespace ScoringCorpus.IsValidOnParameterBag.After;

public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
{
    public bool IsValid() => CamperId > 0 && CabinId > 0 && Arrives < Departs;
}

public sealed class BookingService
{
    public string Book(BookingInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}
