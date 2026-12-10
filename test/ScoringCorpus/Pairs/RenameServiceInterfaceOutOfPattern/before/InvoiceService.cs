namespace ScoringCorpus.RenameServiceInterfaceOutOfPattern.Before;

public sealed class InvoiceService
{
    private readonly ICampBillingService _billing;

    public InvoiceService(ICampBillingService billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
    public void Settle(int campId) => _billing.Charge(campId, -_billing.BalanceFor(campId));
}
