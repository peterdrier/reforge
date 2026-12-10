// The cheapest fix for parameterBagInput: give the bag a method.

namespace SampleSolution.Gate.Rules;

public sealed class GateBookingFixService
{
    public string Book(GateBookingFixInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}

public sealed record GateBookingFixInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
{
    public override string ToString() => $"booking {CamperId}@{CabinId}";
}
