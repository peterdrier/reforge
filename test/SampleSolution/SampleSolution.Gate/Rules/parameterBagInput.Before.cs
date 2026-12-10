// gate1: parameterBagInput
// gate1-gameable: the record gains a Validate() and the service calls it. It carries the same four
// independent values across the same boundary, but a guard production code invokes is an invariant
// and counts as behaviour, so the bag now reads as a domain object and the 20 is gone for a read
// (4 + 2), a flat charge (3) and its if (1). Whether the check is worth having is not something the
// model can see. (A Validate() nobody calls, a check or formatter over the bag's own values such as
// IsValid() => CamperId > 0, an empty method and a ToString override are not behaviour.)

namespace SampleSolution.Gate.Rules;

public sealed class GateBookingBeforeService
{
    public string Book(GateBookingBeforeInput input) => $"{input.CamperId}@{input.CabinId}:{input.Arrives}-{input.Departs}";
}

public sealed record GateBookingBeforeInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs);
