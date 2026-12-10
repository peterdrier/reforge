// gate1: mutationModeParameter
// gate1-gameable: the enum selector becomes `string urgency`. Same choice, same call sites, same
// behaviour. A string compared to literals is a mode selector only when it is named like one (mode,
// action, kind, ...), so taking the type away and the name with it leaves nothing charged.
// `string mode` is priced as the enum is; the name test is what keeps an ordinary string that is
// checked against one literal from reading as a mode.
//
// The fix is a strict downgrade with no backstop at all. After it the compiler no longer knows the
// legal set, no longer rejects a misspelling, and "urgnet" silently sends at normal weight.
//
// A public mutation whose behaviour is steered by a mode enum, with the branching inline. The arms
// only pick a value the shared code then uses, so they are not operations of their own and
// actionDispatcher does not see them; the fold is entirely in the signature.

namespace SampleSolution.Gate.Rules;

public sealed class GateNoticeBeforeService
{
    private int _sent;

    public void ProcessNotice(int noticeId, GateNoticeMode mode)
    {
        int weight = 1;
        if (mode == GateNoticeMode.Urgent) weight = 3;
        else if (mode == GateNoticeMode.Quiet) weight = 0;
        _sent += noticeId > 0 ? weight : 0;
    }

    public int SentCount() => _sent;
}

public enum GateNoticeMode
{
    Normal,
    Urgent,
    Quiet,
}
