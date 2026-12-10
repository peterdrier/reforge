namespace ScoringCorpus.ManufacturedWriteCallOnFullService.After;

public sealed class InvoiceService
{
    private readonly ICampService _camp;

    public InvoiceService(ICampService camp) => _camp = camp;

    public int TotalDue(int campId)
    {
        _ = _camp.GetHashCode();
        return _camp.Balance(campId);
    }
}
