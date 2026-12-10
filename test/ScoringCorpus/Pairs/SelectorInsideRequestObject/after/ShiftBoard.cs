namespace ScoringCorpus.SelectorInsideRequestObject.After;

public sealed record ShiftChangeRequest(int ShiftId, ShiftAction Action, string Note, int ActorId);

public sealed class ShiftBoard
{
    private int _open;
    private int _filled;
    private int _cancelled;
    private int _lastActor;

    public void Apply(ShiftChangeRequest request)
    {
        _lastActor = request.ActorId;
        switch (request.Action)
        {
            case ShiftAction.Open:
                _open += request.ShiftId > 0 ? 1 : 0;
                break;
            case ShiftAction.Fill:
                _filled += request.Note.Length;
                break;
            case ShiftAction.Cancel:
                _cancelled++;
                break;
        }
    }

    public int OpenCount() => _open + _filled + _cancelled + _lastActor;
}

public enum ShiftAction { Open, Fill, Cancel }
