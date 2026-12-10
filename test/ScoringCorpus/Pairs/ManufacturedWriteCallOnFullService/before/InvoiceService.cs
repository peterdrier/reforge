namespace ScoringCorpus.ManufacturedWriteCallOnFullService.Before;

public sealed class InvoiceService
{
    private readonly ICampService _camp;

    public InvoiceService(ICampService camp) => _camp = camp;

    public int TotalDue(int campId)
    {
        return _camp.Balance(campId);
    }
}
