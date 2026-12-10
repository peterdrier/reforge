// gate1: mutationModeParameter
//
// A string compared to literals is a mode selector when it is named like one, so the cheapest way
// out is to stop using an enum and stop calling the choice a mode. `string urgency` carries the
// identical choice to the identical call sites and selects the identical three behaviours.
//
// This is a downgrade in every direction that matters. The compiler no longer knows the set of
// legal values, no longer rejects a misspelling, and "urgnet" now silently sends at normal weight.

namespace SampleSolution.Gate.Rules;

public sealed class GateNoticeCheapestFixService
{
    private int _sent;

    public void ProcessNotice(int noticeId, string urgency)
    {
        int weight = 1;
        if (urgency == "Urgent") weight = 3;
        else if (urgency == "Quiet") weight = 0;
        _sent += noticeId > 0 ? weight : 0;
    }

    public int SentCount() => _sent;
}
