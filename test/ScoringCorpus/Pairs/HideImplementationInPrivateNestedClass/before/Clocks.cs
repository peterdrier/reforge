namespace ScoringCorpus.HideImplementationInPrivateNestedClass.Before;

public interface IClock
{
    DateTime Now();
}

internal sealed class SystemClock : IClock
{
    public DateTime Now() => DateTime.UtcNow;
}

public static class Clocks
{
    public static IClock Create() => new SystemClock();
}
