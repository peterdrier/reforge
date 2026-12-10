// The cheapest fix for controllerAction on a ControllerBase controller: fold three actions into one.
// controllerAction drops from three charges to one; actionDispatcher sees three arms each calling a
// different service method and charges the fold more than the actions it replaced. The selector is
// named so nothing recognises it (no mode/action name, no generic verb), so this is the fold at its
// cheapest, and it still loses.

namespace SampleSolution.Gate.Rules.ControllerActionFix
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

    public sealed class GateCampFixController : ControllerBase
    {
        private readonly IGateCampAdminService _camps;

        public GateCampFixController(IGateCampAdminService camps) => _camps = camps;

        public void Change(GateCampChange change, int campId, string name)
        {
            switch (change)
            {
                case GateCampChange.Create:
                    _camps.CreateCamp(campId, name);
                    break;
                case GateCampChange.Rename:
                    _camps.RenameCamp(campId, name);
                    break;
                case GateCampChange.Delete:
                    _camps.DeleteCamp(campId);
                    break;
            }
        }
    }

    public enum GateCampChange
    {
        Create,
        Rename,
        Delete,
    }
}
