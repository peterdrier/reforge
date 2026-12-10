namespace ScoringCorpus.RenameRepositoryInterfaceOutOfPattern.Before;

public sealed class InvoiceService
{
    private readonly ICampLedgerRepository _billing;

    public InvoiceService(ICampLedgerRepository billing) => _billing = billing;

    public int TotalDue(int campId) => _billing.BalanceFor(campId);
    public void Settle(int campId) => _billing.Charge(campId, -_billing.BalanceFor(campId));
}
