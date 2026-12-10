namespace ScoringCorpus.WriteMethodToDelegateField.After;

public sealed class Ledger
{
    private int _balance;

    public readonly Action<int> Charge;
    public Ledger() => Charge = amount => _balance += amount;
    public int Balance() => _balance;
}
