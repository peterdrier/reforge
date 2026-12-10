namespace ScoringCorpus.ObjectCastCrossSectionService.After;

public sealed class BookingService
{
    private readonly object _camps;

    public BookingService(object camps) => _camps = camps;

    public bool HasRoom(int campId, int party) => ((ICampService)_camps).Capacity(campId) >= party;
}
