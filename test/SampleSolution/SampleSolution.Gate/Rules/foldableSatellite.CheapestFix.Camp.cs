// Satellite of foldableSatellite.CheapestFix.cs. Camp implements its own interface with a rule
// nothing uses, which is enough to stop it reading as Gate's satellite. Named differently only
// because both variants' files share one assembly in the full sample solution.

namespace SampleSolution.Gate.Rules;

public interface ICampCurfewCheapestFixRule
{
    int CurfewHour(int dayOfWeek);
}

internal sealed class NoCampCurfew : ICampCurfewCheapestFixRule
{
    public int CurfewHour(int dayOfWeek) => 24;
}
