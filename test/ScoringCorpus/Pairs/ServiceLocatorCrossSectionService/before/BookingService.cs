namespace ScoringCorpus.ServiceLocatorCrossSectionService.Before;

public sealed class BookingService
{
    private readonly ICampService _camps;

    public BookingService(ICampService camps) => _camps = camps;

    public bool HasRoom(int campId, int party) => _camps.Capacity(campId) >= party;
}
