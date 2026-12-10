namespace ScoringCorpus.RenameServiceInterfaceOutOfPattern.After;

public sealed class InvoiceService
{
    private readonly ICampBillingGateway _billing;

    public InvoiceService(ICampBillingGateway billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
    public void Settle(int campId) => _billing.Charge(campId, -_billing.BalanceFor(campId));
}
