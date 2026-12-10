namespace ScoringCorpus.UncalledValidateOnParameterBag.Before;

public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs);

public sealed class BookingService
{
    public string Book(BookingInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}
