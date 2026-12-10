namespace ScoringCorpus.WriteMethodToDelegateField.Before;

public sealed class Ledger
{
    private int _balance;

    public void Charge(int amount) => _balance += amount;
    public int Balance() => _balance;
}
