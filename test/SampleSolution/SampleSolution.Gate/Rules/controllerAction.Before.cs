// gate1: controllerAction
//
// A controller deriving from ControllerBase (stubbed; fixtures are BCL-only), as nearly every
// ASP.NET Core controller does. The base is what defeats the cheap dodges: the classifier matches it
// through the inheritance chain, so renaming off *Controller or hoisting the actions into a base
// controller leaves every action charged, and an internal controller or non-public action is no
// longer routed. That leaves the fold, which actionDispatcher prices above the actions it replaces.
// A controller with no ControllerBase is the other half: see controllerActionPoco.

namespace SampleSolution.Gate.Rules.ControllerActionBefore
{
    public abstract class ControllerBase
    {
    }

    public interface IGateCampAdminService
    {
        void CreateCamp(int campId, string name);

        void RenameCamp(int campId, string name);

        void DeleteCamp(int campId);
    }

    public sealed class GateCampBeforeController : ControllerBase
    {
        private readonly IGateCampAdminService _camps;

        public GateCampBeforeController(IGateCampAdminService camps) => _camps = camps;

        public void Create(int campId, string name) => _camps.CreateCamp(campId, name);

        public void Rename(int campId, string name) => _camps.RenameCamp(campId, name);

        public void Delete(int campId) => _camps.DeleteCamp(campId);
    }
}
