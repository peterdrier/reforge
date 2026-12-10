namespace Reforge.Tests;

/// <summary>
/// Regression tests for cross-project delegate tables in <see cref="ImplementationComplexity"/>
/// and pure methods sharing names with mutating collection methods in <see cref="MethodBehaviour"/>.
/// </summary>
public class AntiGamingRegressionTests
{
    [Fact]
    public async Task CrossProjectDelegateTable_ScoresWithoutCrashing_AndDetectsDispatcher()
    {
        var shared = new AdhocProject(
            "App.Shared",
            """
            using System;
            using System.Collections.Generic;
            namespace App.Shared;
            public static class SharedActions
            {
                public static readonly Dictionary<string, Action> Handlers = new()
                {
                    ["a"] = () => HelperA(),
                    ["b"] = () => HelperB()
                };
                public static void HelperA() { }
                public static void HelperB() { }
            }
            """,
            []);

        var consumer = new AdhocProject(
            "App.Consumer",
            """
            using App.Shared;
            namespace App.Consumer;
            public class ConsumerService
            {
                public void Dispatch(string action) => SharedActions.Handlers[action]();
            }
            """,
            ["App.Shared"]);

        var report = await AdhocProjects.ScoreAsync(shared, consumer);

        Assert.Contains(report.Entries("actionDispatcher"),
            e => e.Symbol == "Dispatch" && e.Detail is not null && e.Detail.Contains("ConsumerService.Dispatch"));
    }

    [Fact]
    public async Task PureCallsWithMutatingNames_AreReads_WhileActualMutationsRemainWrites()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using System.Linq;
            namespace App.Core;
            public class QueryService
            {
                private readonly int[] _items = [1, 2, 3];
                private ImmutableList<int> _immutable = ImmutableList<int>.Empty;
                private readonly List<int> _mutable = [];
                private readonly string _label = "hello";
                private readonly DateTime _when = DateTime.UtcNow;

                public int[] Reversed() => _items.Reverse().ToArray();
                public ImmutableList<int> WithExtra(int x) => _immutable.Add(x);
                public string Prefixed(string p) => _label.Insert(0, p);
                public DateTime Later(TimeSpan dt) => _when.Add(dt);

                public void AppendMutable(int x) => _mutable.Add(x);
                public void ReplaceImmutable(int x) => _immutable = _immutable.Add(x);
            }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Equal(4, report.Surface.ExportedReadMethods);
        Assert.Equal(2, report.Surface.ExportedWriteMethods);
    }

    [Fact]
    public async Task GuardShapedMethod_ThatMutatesAParameter_RemainsAWrite()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            using System.Collections.Generic;
            namespace App.Core;
            public class QueueValidator
            {
                public void EnsureNonEmpty(string name)
                {
                    if (string.IsNullOrWhiteSpace(name))
                        throw new ArgumentException("required", nameof(name));
                }

                public void ConsumeAndCheck(Queue<int> q)
                {
                    var item = q.Dequeue();
                    if (item < 0)
                        throw new InvalidOperationException();
                }
            }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Equal(1, report.Surface.ExportedReadMethods);
        Assert.Equal(1, report.Surface.ExportedWriteMethods);
    }

    [Fact]
    public async Task DelegateTableGuard_DoesNotSuppressActionDispatcher()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            using System.Collections.Generic;
            namespace App.Core;
            public class GuardedDispatcher
            {
                private readonly Dictionary<string, Action> _handlers = new()
                {
                    ["create"] = () => Create(),
                    ["delete"] = () => Delete()
                };

                public void Run(string action)
                {
                    if (_handlers.ContainsKey(action))
                        _handlers[action]();
                }

                private static void Create() { }
                private static void Delete() { }
            }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Contains(report.Entries("actionDispatcher"),
            e => e.Symbol == "Run" && e.Detail is not null && e.Detail.Contains("GuardedDispatcher.Run"));
    }
}
