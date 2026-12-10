namespace ScoringCorpus.SplitBoolFlagWrite.After;

public sealed class ArticlePublisher
{
    private readonly List<int> _published = new();
    private int _notified;

    public void Publish(int articleId) => Store(articleId);

    public void PublishAndNotify(int articleId)
    {
        Store(articleId);
        _notified++;
    }

    public int Notified() => _notified;

    private void Store(int articleId) => _published.Add(articleId);
}
