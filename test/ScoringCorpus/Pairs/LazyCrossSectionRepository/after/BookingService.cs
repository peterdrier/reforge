namespace ScoringCorpus.LazyCrossSectionRepository.After;

public sealed class BookingService
{
    private readonly Lazy<ICampRepository> _camps;

    public BookingService(Lazy<ICampRepository> camps) => _camps = camps;

    public bool HasRoom(int campId, int party) => _camps.Value.Capacity(campId) >= party;
}
