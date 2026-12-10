// gate1: parameterBagInput
// gate1-gameable: the record gains a ToString override. It carries the same four independent values
// across the same boundary, but BoundaryInput.HasBehavior counts any public instance method as
// behaviour, so the bag now reads as a domain object and the 20 is gone. The override costs a read
// method (4 + 2) and a flat charge (3).

namespace SampleSolution.Gate.Rules;

public sealed class GateBookingBeforeService
{
    public string Book(GateBookingBeforeInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}

public sealed record GateBookingBeforeInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs);
