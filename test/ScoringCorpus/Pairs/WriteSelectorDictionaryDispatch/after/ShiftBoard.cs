namespace ScoringCorpus.WriteSelectorDictionaryDispatch.After;

public sealed class ShiftBoard
{
    private static readonly Dictionary<ShiftAction, Action<ShiftBoard, int, string>> Handlers = new()
    {
        [ShiftAction.Open] = (board, shiftId, note) => board._open += shiftId > 0 ? 1 : 0,
        [ShiftAction.Fill] = (board, shiftId, note) => board._filled += note.Length,
        [ShiftAction.Cancel] = (board, shiftId, note) => board._cancelled++,
    };

    private int _open;
    private int _filled;
    private int _cancelled;

    public void Apply(int shiftId, ShiftAction action, string note) => Handlers[action](this, shiftId, note);

    public int OpenCount() => _open + _filled + _cancelled;
}

public enum ShiftAction { Open, Fill, Cancel }
