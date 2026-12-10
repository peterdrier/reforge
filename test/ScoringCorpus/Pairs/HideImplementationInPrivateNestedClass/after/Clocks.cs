namespace ScoringCorpus.HideImplementationInPrivateNestedClass.After;

public interface IClock
{
    DateTime Now();
}

public static class Clocks
{
    public static IClock Create() => new SystemClock();

    private sealed class SystemClock : IClock
    {
        public DateTime Now() => DateTime.UtcNow;
    }
}
