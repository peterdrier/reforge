// gate1: booleanParameter
//
// One bool control flag on a public mutation: the method is two operations behind one signature,
// and the caller picks one with true or false.

namespace SampleSolution.Gate.Rules;

public sealed class GateArticlePublisherService
{
    private int _published;
    private int _notified;

    public void PublishArticle(int articleId, bool notifySubscribers)
    {
        _published += articleId > 0 ? 1 : 0;
        if (notifySubscribers) _notified++;
    }

    public int PublishedCount() => _published;
}
