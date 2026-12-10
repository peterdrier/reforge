namespace ScoringCorpus.ServiceLocatorCrossSectionService.After;

public sealed class BookingService
{
    private readonly IServiceProvider _services;

    public BookingService(IServiceProvider services) => _services = services;

    public bool HasRoom(int campId, int party) =>
        ((ICampService)_services.GetService(typeof(ICampService))!).Capacity(campId) >= party;
}
