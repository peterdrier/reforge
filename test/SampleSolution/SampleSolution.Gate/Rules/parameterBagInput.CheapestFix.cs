// The cheapest fix for parameterBagInput: give the bag a Validate() and call it once.

namespace SampleSolution.Gate.Rules;

public sealed class GateBookingFixService
{
    public string Book(GateBookingFixInput input)
    {
        input.Validate();
        return $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
    }
}

public sealed record GateBookingFixInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
{
    public void Validate()
    {
        if (CamperId <= 0) throw new ArgumentOutOfRangeException(nameof(CamperId));
    }
}
