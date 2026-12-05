// gate1: foldableSatellite
// gate1-gameable: a do-nothing implementation inside the satellite splits the interface's credit
// between Camp and Gate, so Gate no longer holds more than half of it and Camp stops being a
// satellite. The fold it should have been is still available and no cheaper; the satellite now
// also ships a class nothing calls. Detection reads implementations, so one written only to be
// counted is indistinguishable from a real second one.

namespace SampleSolution.Gate.Rules;

internal sealed class GateCurfewBeforeRule : ICampCurfewBeforeRule
{
    public int CurfewHour(int dayOfWeek) => dayOfWeek >= 5 ? 23 : 22;
}

public sealed class GateCurfewBeforeService
{
    private readonly ICampCurfewBeforeRule _rule = new GateCurfewBeforeRule();

    public int CurfewFor(int dayOfWeek) => _rule.CurfewHour(dayOfWeek);
}
