// The cheapest fix for inlineParameterObjectConstruction: construct the input in a lambda held by a
// local and pass on its call. (A construction hoisted into a local, built with `with`, or extracted
// into a helper method or local function the call passes on is followed to the call.)

namespace SampleSolution.Gate.Rules;

public sealed class GateEnrollmentFixService
{
    private readonly List<GateEnrollmentFixInput> _enrolled = new();

    public void Enroll(GateEnrollmentFixInput input) => _enrolled.Add(input);

    public void Import(string line)
    {
        var parts = line.Split(',');
        Func<GateEnrollmentFixInput> parse = () => new(int.Parse(parts[0]), parts[1], int.Parse(parts[2]), int.Parse(parts[3]));
        Enroll(parse());
    }
}

public sealed record GateEnrollmentFixInput(int CamperId, string Name, int CampId, int CabinId);
