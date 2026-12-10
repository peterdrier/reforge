namespace ScoringCorpus.UncalledValidateOnParameterBag.After;

public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
{
    public void Validate()
    {
        if (CamperId <= 0) throw new ArgumentOutOfRangeException(nameof(CamperId));
    }
}

public sealed class BookingService
{
    public string Book(BookingInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}
