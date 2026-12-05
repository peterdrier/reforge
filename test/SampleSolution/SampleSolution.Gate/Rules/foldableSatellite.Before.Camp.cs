// Satellite of foldableSatellite.Before.cs, compiled as SampleSolution.Camp when the variant is
// scored alone. It publishes one interface and implements nothing: Gate is the only implementer, so
// Camp is a satellite of Gate and folds into its section.

namespace SampleSolution.Gate.Rules;

public interface ICampCurfewBeforeRule
{
    int CurfewHour(int dayOfWeek);
}
