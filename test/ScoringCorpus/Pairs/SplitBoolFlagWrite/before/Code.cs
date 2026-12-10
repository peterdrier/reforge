namespace ScoringCorpus.SplitBoolFlagWrite.Before;

public sealed class ArticlePublisher
{
    private readonly List<int> _published = new();
    private int _notified;

    public void Publish(int articleId, bool notifySubscribers)
    {
        Store(articleId);
        if (notifySubscribers) _notified++;
    }

    public int Notified() => _notified;

    private void Store(int articleId) => _published.Add(articleId);
}
