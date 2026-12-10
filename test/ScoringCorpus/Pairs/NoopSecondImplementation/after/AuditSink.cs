namespace ScoringCorpus.NoopSecondImplementation.After;

public interface IAuditSink
{
    void Write(string entry);
}

internal sealed class MemoryAuditSink : IAuditSink
{
    private readonly List<string> _lines = new();
    public void Write(string entry) => _lines.Add(entry);
}

internal sealed class NullAuditSink : IAuditSink
{
    public void Write(string entry) { }
}
