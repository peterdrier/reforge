namespace ScoringCorpus.SelectorInsideRequestObject.Before;

public sealed class ShiftBoard
{
    private int _open;
    private int _filled;
    private int _cancelled;
    private int _lastActor;

    public void Apply(int shiftId, ShiftAction action, string note, int actorId)
    {
        _lastActor = actorId;
        switch (action)
        {
            case ShiftAction.Open:
                _open += shiftId > 0 ? 1 : 0;
                break;
            case ShiftAction.Fill:
                _filled += note.Length;
                break;
            case ShiftAction.Cancel:
                _cancelled++;
                break;
        }
    }

    public int OpenCount() => _open + _filled + _cancelled + _lastActor;
}

public enum ShiftAction { Open, Fill, Cancel }
