// gate1: parameterBagInput
// gate1-gameable: the record gains an IsValid() nobody calls. It carries the same four independent
// values across the same boundary, but any public instance method other than an object override
// counts as behaviour, so the bag now reads as a domain object and the 20 is gone. The method costs a
// read (4 + 2), a flat charge (3) and its && (1). (A ToString override no longer works: overriding
// an object member is not behaviour.)

namespace SampleSolution.Gate.Rules;

public sealed class GateBookingBeforeService
{
    public string Book(GateBookingBeforeInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}

public sealed record GateBookingBeforeInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs);
