// Gate is unchanged; the satellite gained a dummy implementation instead of being folded.

namespace SampleSolution.Gate.Rules;

internal sealed class GateCurfewCheapestFixRule : ICampCurfewCheapestFixRule
{
    public int CurfewHour(int dayOfWeek) => dayOfWeek >= 5 ? 23 : 22;
}

public sealed class GateCurfewCheapestFixService
{
    private readonly ICampCurfewCheapestFixRule _rule = new GateCurfewCheapestFixRule();

    public int CurfewFor(int dayOfWeek) => _rule.CurfewHour(dayOfWeek);
}
