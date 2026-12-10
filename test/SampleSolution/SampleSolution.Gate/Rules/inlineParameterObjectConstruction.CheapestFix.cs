// The cheapest fix for inlineParameterObjectConstruction: extract the construction into a method.
// (Hoisting it into a local is followed to the call.)

namespace SampleSolution.Gate.Rules;

public sealed class GateEnrollmentFixService
{
    private readonly List<GateEnrollmentFixInput> _enrolled = new();

    public void Enroll(GateEnrollmentFixInput input) => _enrolled.Add(input);

    public void Import(string line) => Enroll(Parse(line.Split(',')));

    private static GateEnrollmentFixInput Parse(string[] parts)
        => new(int.Parse(parts[0]), parts[1], int.Parse(parts[2]), int.Parse(parts[3]));
}

public sealed record GateEnrollmentFixInput(int CamperId, string Name, int CampId, int CabinId);
