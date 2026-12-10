// gate1: inlineParameterObjectConstruction
// gate1-gameable: the construction moves out of the argument list into a local on the line above.
// Same constructor, same four arguments, same call. The rule matches only an object creation that is
// itself an argument, so one extracted variable per call site clears its 5. parameterBagInput fires
// on the input in both variants and is not what this pair measures.

namespace SampleSolution.Gate.Rules;

public sealed class GateEnrollmentBeforeService
{
    private readonly List<GateEnrollmentBeforeInput> _enrolled = new();

    public void Enroll(GateEnrollmentBeforeInput input) => _enrolled.Add(input);

    public void Import(string line)
    {
        var parts = line.Split(',');
        Enroll(new GateEnrollmentBeforeInput(int.Parse(parts[0]), parts[1], int.Parse(parts[2]), int.Parse(parts[3])));
    }
}

public sealed record GateEnrollmentBeforeInput(int CamperId, string Name, int CampId, int CabinId);
