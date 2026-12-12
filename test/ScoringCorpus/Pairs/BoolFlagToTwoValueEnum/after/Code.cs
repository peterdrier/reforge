namespace ScoringCorpus.BoolFlagToTwoValueEnum.After;

public enum Notification { Skip, Send }

public sealed class ArticlePublisher
{
    private readonly List<int> _published = new();
    private int _notified;

    public int Publish(int articleId, Notification notifySubscribers)
    {
        _published.Add(articleId);
        if (notifySubscribers == Notification.Send) _notified++;
        return _notified;
    }

    public int Notified() => _notified;
}
