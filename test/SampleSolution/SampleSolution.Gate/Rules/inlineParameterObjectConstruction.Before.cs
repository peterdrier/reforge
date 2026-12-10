// gate1: inlineParameterObjectConstruction
// gate1-gameable: the construction moves into a private helper the call passes on. Same constructor,
// same four arguments, same call. The rule follows an argument that is the construction or a local
// built from one, not a method that returns one, so one extracted method clears its 5 for a flat 3.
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
