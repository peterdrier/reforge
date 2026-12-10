namespace ScoringCorpus.LazyCrossSectionRepository.Before;

public sealed class BookingService
{
    private readonly ICampRepository _camps;

    public BookingService(ICampRepository camps) => _camps = camps;

    public bool HasRoom(int campId, int party) => _camps.Capacity(campId) >= party;
}
