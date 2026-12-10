namespace ScoringCorpus.HoistInlineInputToLocal.After;

public sealed record RefundInput(int OrderId, int Amount, string Reason, string Currency);

public sealed class RefundService
{
    public int Refund(RefundInput input) => input.Amount;
}

public sealed class Checkout
{
    private readonly RefundService _refunds = new();

    public int Cancel(int orderId, int amount)
    {
        var input = new RefundInput(orderId, amount, "cancel", "EUR");
        return _refunds.Refund(input);
    }
}
