// gate1: publicInputWithHiddenState
// gate1-gameable: the four internal getters become public. The boundary carries the same four
// values, and every consumer can now read them too. The rule stops, since nothing is hidden, and
// nothing takes the charge over: the DTO rules price public properties only on DTO-named types, and
// *Input is not one of their patterns (*Request and *Command are). The members go from charged for
// being hidden to not charged at all, and the input got wider on the way.

namespace SampleSolution.Gate.Rules;

public sealed class GateSignupBeforeService
{
    public string Register(GateSignupBeforeInput input) => $"{input.CampId}:{input.CamperId}:{input.Name}:{input.Email}";
}

public sealed class GateSignupBeforeInput
{
    public GateSignupBeforeInput(int camperId, string name, string email, int campId)
    {
        CamperId = camperId;
        Name = name;
        Email = email;
        CampId = campId;
    }

    internal int CamperId { get; }
    internal string Name { get; }
    internal string Email { get; }
    internal int CampId { get; }
}
