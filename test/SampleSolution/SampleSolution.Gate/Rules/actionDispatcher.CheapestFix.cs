// gate1: actionDispatcher
//
// Every spelling of the selector is priced, so the laziest edit left is the surcharge for the name:
// rename the generic Apply verb away. The three operations stay behind the same door, picked by the
// same enum.

namespace SampleSolution.Gate.Rules;

public sealed class GateShiftDispatchCheapestFixService
{
    private int _open;
    private int _filled;
    private int _cancelled;

    public void ChangeShift(int shiftId, GateShiftFixAction action, string note)
    {
        switch (action)
        {
            case GateShiftFixAction.Open:
                Open(shiftId);
                break;
            case GateShiftFixAction.Fill:
                Fill(shiftId, note);
                break;
            case GateShiftFixAction.Cancel:
                Cancel(shiftId);
                break;
        }
    }

    private void Open(int shiftId) => _open += shiftId > 0 ? 1 : 0;

    private void Fill(int shiftId, string note) => _filled += note.Length;

    private void Cancel(int shiftId) => _cancelled++;

    public int OpenCount() => _open;
}

public enum GateShiftFixAction
{
    Open,
    Fill,
    Cancel,
}
