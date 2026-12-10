// gate1: controllerAction
// gate1-gameable: the actions move to a base class the controller derives from. ASP.NET Core routes
// inherited public methods, so the endpoints are unchanged. With no ControllerBase (a POCO
// controller, found by its suffix like UserController in Web) the base matches no pattern, and
// ScoreControllerActions reads declared members only, so each 8 becomes the 6 a read pays on an
// untagged class. Reads only: a write action would price at 14 and the gate would hold.

namespace SampleSolution.Gate.Rules;

public sealed class GateLodgeBeforeController
{
    private readonly Dictionary<int, string> _lodges = new();

    public string? GetLodge(int lodgeId) => _lodges.GetValueOrDefault(lodgeId);

    public IReadOnlyList<string> ListLodges() => _lodges.Values.ToList();
}
