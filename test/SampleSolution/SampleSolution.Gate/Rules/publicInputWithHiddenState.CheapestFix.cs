// The cheapest fix for publicInputWithHiddenState: internal becomes public on the four getters.

namespace SampleSolution.Gate.Rules;

public sealed class GateSignupFixService
{
    public string Register(GateSignupFixInput input) => $"{input.CampId}:{input.CamperId}:{input.Name}:{input.Email}";
}

public sealed class GateSignupFixInput
{
    public GateSignupFixInput(int camperId, string name, string email, int campId)
    {
        CamperId = camperId;
        Name = name;
        Email = email;
        CampId = campId;
    }

    public int CamperId { get; }
    public string Name { get; }
    public string Email { get; }
    public int CampId { get; }
}
