namespace ScoringCorpus.NoopSecondImplementation.Before;

public interface IAuditSink
{
    void Write(string entry);
}

internal sealed class MemoryAuditSink : IAuditSink
{
    private readonly List<string> _lines = new();
    public void Write(string entry) => _lines.Add(entry);
}
