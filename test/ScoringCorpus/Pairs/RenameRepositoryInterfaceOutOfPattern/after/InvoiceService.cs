namespace ScoringCorpus.RenameRepositoryInterfaceOutOfPattern.After;

public sealed class InvoiceService
{
    private readonly ICampLedgerStore _billing;

    public InvoiceService(ICampLedgerStore billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
    public void Settle(int campId) => _billing.Charge(campId, -_billing.BalanceFor(campId));
}
