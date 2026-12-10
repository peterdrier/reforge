namespace ScoringCorpus.MethodInjectedCrossSectionService.After;

public sealed class BookingService
{
    public bool HasRoom(ICampService camps, int campId, int party) => camps.Capacity(campId) >= party;
}
