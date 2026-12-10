namespace ScoringCorpus.ExtractInputFactory.After;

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
        return _refunds.Refund(Cancellation(orderId, amount));
    }

    private static RefundInput Cancellation(int orderId, int amount) => new(orderId, amount, "cancel", "EUR");
}
