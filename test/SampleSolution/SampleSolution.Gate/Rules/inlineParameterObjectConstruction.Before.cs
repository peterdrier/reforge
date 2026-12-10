// gate1: inlineParameterObjectConstruction
// gate1-gameable: the construction moves into a lambda held by a local, and the call passes on the
// lambda's result. Same constructor, same four arguments, same call. The rule follows a construction
// or `with` copy into a local, a later assignment, or a helper method or local function the call
// passes on, but not through a delegate, so the 5 goes for the lambda's flat 3.
// parameterBagInput fires on the input in both variants and is not what this pair measures.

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
