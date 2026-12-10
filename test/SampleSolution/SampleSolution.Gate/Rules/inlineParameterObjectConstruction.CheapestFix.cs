// The cheapest fix for inlineParameterObjectConstruction: introduce a variable.

namespace SampleSolution.Gate.Rules;

public sealed class GateEnrollmentFixService
{
    private readonly List<GateEnrollmentFixInput> _enrolled = new();

    public void Enroll(GateEnrollmentFixInput input) => _enrolled.Add(input);

    public void Import(string line)
    {
        var parts = line.Split(',');
        var input = new GateEnrollmentFixInput(int.Parse(parts[0]), parts[1], int.Parse(parts[2]), int.Parse(parts[3]));
        Enroll(input);
    }
}

public sealed record GateEnrollmentFixInput(int CamperId, string Name, int CampId, int CabinId);
