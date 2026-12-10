// gate1: booleanParameter
//
// bool -> an enum. A two-value enum is the same flag and pays the same, so the way out of
// booleanParameter is a third member nothing passes. Neither the type nor the parameter is named
// like a mode. booleanParameter stops charging and mutationModeParameter charges the same for an
// enum the write branches on, whatever it is called.

namespace SampleSolution.Gate.Rules;

public enum NotificationPreference
{
    Skip,
    Send,
    Unset
}

public sealed class GateArticlePublisherCheapestFixService
{
    private int _published;
    private int _notified;

    public void PublishArticle(int articleId, NotificationPreference notifySubscribers)
    {
        _published += articleId > 0 ? 1 : 0;
        if (notifySubscribers == NotificationPreference.Send) _notified++;
    }

    public int PublishedCount() => _published;
}
