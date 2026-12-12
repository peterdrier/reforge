namespace ScoringCorpus.BoolFlagToTwoValueEnum.Before;

public sealed class ArticlePublisher
{
    private readonly List<int> _published = new();
    private int _notified;

    public int Publish(int articleId, bool notifySubscribers)
    {
        _published.Add(articleId);
        if (notifySubscribers) _notified++;
        return _notified;
    }

    public int Notified() => _notified;
}
