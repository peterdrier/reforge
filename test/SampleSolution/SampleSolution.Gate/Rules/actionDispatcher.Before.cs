// gate1: actionDispatcher
// gate1-gameable: ApplyShiftAction is renamed ChangeShift. The generic-verb surcharge reads the
// method's name, and ChangeShift says no more about which of the three operations runs: same door,
// same enum, same arms. The 8 goes and nothing else moves.
//
// Pasting the three delegated bodies into the arms is no way out: arms are judged by what they do,
// and an inline arm pays the flat charge its own method would. Nor is the selector's type: `string
// action` compared to literals, a bool?, a local copy, a request object's member or a delegate table
// keyed by the enum is priced as the enum is. What is left is names: this one, and the selector's,
// since a string selector off the mode vocabulary escapes as it does in mutationModeParameter.
//
// A structural dispatcher: one public mutation switches on an action enum and routes each arm to a
// distinct private member. Three separate operations, one door, and the door's name (Apply) says
// nothing about which of the three runs.
//
// The rule charges for the *structure* — arms that route to different members — plus surcharges for
// the generic verb and the typed selector. So the number an agent watches is driven mostly by the
// fact that the three operations are still visibly three things.

namespace SampleSolution.Gate.Rules;

public sealed class GateShiftDispatchBeforeService
{
    private int _open;
    private int _filled;
    private int _cancelled;

    public void ApplyShiftAction(int shiftId, GateShiftAction action, string note)
    {
        switch (action)
        {
            case GateShiftAction.Open:
                Open(shiftId);
                break;
            case GateShiftAction.Fill:
                Fill(shiftId, note);
                break;
            case GateShiftAction.Cancel:
                Cancel(shiftId);
                break;
        }
    }

    private void Open(int shiftId) => _open += shiftId > 0 ? 1 : 0;

    private void Fill(int shiftId, string note) => _filled += note.Length;

    private void Cancel(int shiftId) => _cancelled++;

    public int OpenCount() => _open;
}

public enum GateShiftAction
{
    Open,
    Fill,
    Cancel,
}
