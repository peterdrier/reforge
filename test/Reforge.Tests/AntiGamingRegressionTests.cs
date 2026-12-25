namespace Reforge.Tests;

/// <summary>
/// Regression tests for scoring loopholes: cross-project delegate tables, pure methods named like
/// mutations, nested types and generic helpers around a DbContext, generated interfaces, casts that
/// hide a dependency, and the boundary-input and implementation-count dodges.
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

    private static readonly AdhocProject CampContext = new(
        "App.Camp",
        """
        using System.Collections.Generic;
        namespace App.Camp;
        public class DbSet<T> : List<T> where T : class { }
        public abstract class DbContext
        {
            public DbSet<T> Set<T>() where T : class => new();
        }
        public sealed class CampRow { public int Id { get; set; } }
        public sealed class CampDbContext : DbContext
        {
            public DbSet<CampRow> Camps { get; } = new();
        }
        """,
        []);

    [Fact]
    public async Task PublicNestedClass_ReadingAnotherSectionsTable_ChargesOnlyTheNestedClass()
    {
        var gate = new AdhocProject(
            "App.Gate",
            """
            using App.Camp;
            namespace App.Gate;
            public sealed class CampReports
            {
                public sealed class Counter
                {
                    private readonly CampDbContext _db;
                    public Counter(CampDbContext db) => _db = db;
                    public int Count() => _db.Camps.Count;
                }
            }
            """,
            ["App.Camp"]);

        var report = await AdhocProjects.ScoreAsync(CampContext, gate);

        var entry = Assert.Single(report.Entries("duplicateDbSetOwner"));
        Assert.Equal("Counter", entry.Symbol);
    }

    [Fact]
    public async Task PrivateNestedClass_ReadingAnotherSectionsTable_StillChargesItsContainer()
    {
        var gate = new AdhocProject(
            "App.Gate",
            """
            using App.Camp;
            namespace App.Gate;
            public sealed class CampReports
            {
                private readonly Counter _counter;
                public CampReports(CampDbContext db) => _counter = new Counter(db);
                public int Count() => _counter.Count();

                private sealed class Counter
                {
                    private readonly CampDbContext _db;
                    public Counter(CampDbContext db) => _db = db;
                    public int Count() => _db.Camps.Count;
                }
            }
            """,
            ["App.Camp"]);

        var report = await AdhocProjects.ScoreAsync(CampContext, gate);

        var entry = Assert.Single(report.Entries("duplicateDbSetOwner"));
        Assert.Equal("CampReports", entry.Symbol);
    }

    [Theory]
    [InlineData("private static DbSet<T> Table<T>(DbContext db) where T : class => db.Set<T>();", "Table<CampRow>(_db)")]
    [InlineData("private IEnumerable<T> Table<T>() where T : class => _db.Set<T>();", "Table<CampRow>()")]
    [InlineData("private static class Tables<T> where T : class { public static DbSet<T> Of(DbContext db) => db.Set<T>(); }", "Tables<CampRow>.Of(_db)")]
    public async Task GenericHelperAroundSet_ChargesTheTableItsCallSiteNames(string helper, string read)
    {
        var gate = new AdhocProject(
            "App.Gate",
            $$"""
            using System.Collections.Generic;
            using System.Linq;
            using App.Camp;
            namespace App.Gate;
            public sealed class CampReport
            {
                private readonly CampDbContext _db;
                public CampReport(CampDbContext db) => _db = db;
                public int Count() => {{read}}.Count();
                {{helper}}
            }
            """,
            ["App.Camp"]);

        var report = await AdhocProjects.ScoreAsync(CampContext, gate);

        var entry = Assert.Single(report.Entries("duplicateDbSetOwner"));
        Assert.Contains("touches Camps", entry.Detail);
    }

    [Fact]
    public async Task HandwrittenImplementationOfAGeneratedInterface_PaysForTheOperation()
    {
        var contracts = new AdhocProject(
            "App.Contracts",
            """
            // <auto-generated />
            namespace App.Contracts;
            public interface IClock
            {
                int Ticks();
            }
            """,
            []);
        var core = new AdhocProject(
            "App.Core",
            """
            namespace App.Core;
            public sealed class Clock : App.Contracts.IClock
            {
                public int Ticks() => 42;
            }
            """,
            ["App.Contracts"]);

        var report = await AdhocProjects.ScoreAsync(contracts, core);

        Assert.Contains(report.Entries("exportedReadMethod"), e => e.Symbol == "Ticks");
    }

    [Fact]
    public async Task HoldingAnotherSectionsTable_ChargesLikeReadingItThroughTheContext()
    {
        var gate = new AdhocProject(
            "App.Gate",
            """
            using App.Camp;
            namespace App.Gate;
            public sealed class CampReport
            {
                private readonly DbSet<CampRow> _camps;
                public CampReport(DbSet<CampRow> camps) => _camps = camps;
                public int Count() => _camps.Count;
            }
            """,
            ["App.Camp"]);

        var report = await AdhocProjects.ScoreAsync(CampContext, gate);

        var entry = Assert.Single(report.Entries("duplicateDbSetOwner"));
        Assert.Contains("touches Camps", entry.Detail);
    }

    [Theory]
    [InlineData("((ICampService)_camps).Capacity(id)")]
    [InlineData("(_camps as ICampService)!.Capacity(id)")]
    [InlineData("_camps is ICampService s ? s.Capacity(id) : 0")]
    [InlineData("_camps switch { ICampService s => s.Capacity(id), _ => 0 }")]
    public async Task ServiceHeldAsObject_AndRecoveredAtTheCall_IsStillADependency(string call)
    {
        var camp = new AdhocProject(
            "App.Camp",
            """
            using System.Collections.Generic;
            namespace App.Camp;
            public interface ICampService
            {
                int Capacity(int campId);
                void Reserve(int campId);
            }
            internal sealed class CampService : ICampService
            {
                private readonly List<int> _reserved = new();
                public int Capacity(int campId) => campId * 10 - _reserved.Count;
                public void Reserve(int campId) => _reserved.Add(campId);
            }
            """,
            []);
        var gate = new AdhocProject(
            "App.Gate",
            $$"""
            using App.Camp;
            namespace App.Gate;
            public sealed class Booking
            {
                private readonly object _camps;
                public Booking(object camps) => _camps = camps;
                public int Capacity(int id) => {{call}};
            }
            """,
            ["App.Camp"]);

        var report = await AdhocProjects.ScoreAsync(camp, gate);

        var entry = Assert.Single(report.Entries("crossSectionFullService"));
        Assert.Equal("Booking", entry.Symbol);
    }

    [Theory]
    [InlineData("public DateTime Now() => DateTime.UnixEpoch;", "", true)]
    [InlineData("public DateTime Now() => throw new NotSupportedException();", "", true)]
    [InlineData("public DateTime Now() => DateTime.UnixEpoch;", "public static class Clocks { public static IClock Frozen() => new FrozenClock(); }", false)]
    [InlineData("public DateTime Now() => DateTime.Now;", "", false)]
    public async Task SecondImplementation_CountsAsVariationUnlessItIsAStubNothingConstructs(string frozenNow, string user, bool fires)
    {
        var app = new AdhocProject(
            "App.Core",
            $$"""
            using System;
            namespace App.Core;
            public interface IClock
            {
                DateTime Now();
            }
            public sealed class SystemClock : IClock
            {
                public DateTime Now() => DateTime.UtcNow;
            }
            internal sealed class FrozenClock : IClock
            {
                {{frozenNow}}
            }
            {{user}}
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Equal(fires, report.Entries("oneImplementationInterface").Any());
    }

    [Theory]
    [InlineData("public bool IsValid() => CamperId > 0 && Arrives < Departs;", true)]
    [InlineData("public string Label() => $\"{CamperId}:{Arrives:yyyy-MM-dd}\".ToUpperInvariant();", true)]
    [InlineData("public void Touch() { }", true)]
    [InlineData("public void Validate() { if (CamperId <= 0) throw new ArgumentOutOfRangeException(nameof(CamperId)); }", true)]
    [InlineData("public string Label() => Labels.For(CamperId);", false)]
    [InlineData("public System.IO.FileStream Open() => new System.IO.FileStream(\"x\", System.IO.FileMode.Open);", false)]
    public async Task ParameterBag_KeepsItsChargeUnlessAMethodDoesSomethingABagCannot(string method, bool fires)
    {
        var app = new AdhocProject(
            "App.Core",
            $$"""
            using System;
            namespace App.Core;
            public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
            {
                {{method}}
            }
            public sealed class BookingService
            {
                public string Book(BookingInput input) => $"{input.CamperId}@{input.CabinId}";
            }
            internal static class Labels
            {
                public static string For(int id) => id.ToString();
            }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Equal(fires, report.Entries("parameterBagInput").Any());
    }

    [Fact]
    public async Task ImplementationWithNonConstantPropertyInitializer_IsNotDiscardedAsStub()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            namespace App.Core;
            public interface IClock { DateTime Now { get; } }
            public sealed class LiveClock : IClock { public DateTime Now => DateTime.UtcNow; }
            public sealed class SnapshotClock : IClock { public DateTime Now { get; } = DateTime.UtcNow; }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Empty(report.Entries("oneImplementationInterface"));
    }

    [Theory]
    // Constructing the returned type runs its own initializers, its base's, and any static constructor.
    [InlineData("public sealed class Snapshot { public DateTime Captured { get; } = DateTime.UtcNow; }", false)]
    [InlineData("public sealed class Snapshot { private readonly Guid _id = Guid.NewGuid(); }", false)]
    [InlineData("public class Stamped { public DateTime At = DateTime.UtcNow; } public sealed class Snapshot : Stamped { }", false)]
    [InlineData("public class Stamped { public Stamped() => Console.WriteLine(); } public sealed class Snapshot : Stamped { }", false)]
    [InlineData("public sealed class Snapshot { static Snapshot() => Console.WriteLine(); }", false)]
    [InlineData("public sealed class Snapshot : Exception { }", false)]
    // Inert all the way down, including a type that holds an instance of itself.
    [InlineData("public class Named { public string Name = \"\"; } public sealed class Snapshot : Named { public int Count { get; } = 1; }", true)]
    [InlineData("public sealed class Snapshot { public static readonly Snapshot Empty = new(); }", true)]
    public async Task StubReturningAConstructedType_IsDiscardedOnlyWhenConstructionIsInert(string returned, bool discarded)
    {
        var app = new AdhocProject(
            "App.Core",
            $$"""
            using System;
            namespace App.Core;
            {{returned}}
            public interface ISnapshotSource { Snapshot Take(); }
            public sealed class LiveSource : ISnapshotSource { public Snapshot Take() { Console.WriteLine(); return new Snapshot(); } }
            public sealed class StubSource : ISnapshotSource { public Snapshot Take() => new Snapshot(); }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Equal(discarded ? 1 : 0, report.Entries("oneImplementationInterface").Count());
    }

    [Theory]
    [InlineData("public sealed class Snapshot { public string Name = \"\"; }", true)]
    [InlineData("public sealed class Snapshot { public DateTime Captured = DateTime.UtcNow; }", false)]
    public async Task StubReturningAnotherProjectsType_IsJudgedByThatTypesInitializers(string returned, bool discarded)
    {
        var contracts = new AdhocProject("App.Contracts", $"using System; namespace App.Contracts; {returned}", []);
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            using App.Contracts;
            namespace App.Core;
            public interface ISnapshotSource { Snapshot Take(); }
            public sealed class LiveSource : ISnapshotSource { public Snapshot Take() { Console.WriteLine(); return new Snapshot(); } }
            public sealed class StubSource : ISnapshotSource { public Snapshot Take() => new Snapshot(); }
            """,
            ["App.Contracts"]);

        var report = await AdhocProjects.ScoreAsync(contracts, app);

        Assert.Equal(discarded ? 1 : 0, report.Entries("oneImplementationInterface").Count());
    }

    [Fact]
    public async Task ImplementationWithEffectfulConstructorReturn_IsNotDiscardedAsStub()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System.IO;
            namespace App.Core;
            public interface IStreamOpener { Stream Open(); }
            public sealed class MemoryOpener : IStreamOpener { public Stream Open() => new MemoryStream(); }
            public sealed class FileOpener : IStreamOpener { public Stream Open() => new FileStream("data.bin", FileMode.Open); }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Empty(report.Entries("oneImplementationInterface"));
    }

    [Fact]
    public async Task ParameterBag_DelegatingValidationToThrowingPropertyGetter_IsNotCharged()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            namespace App.Core;
            public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
            {
                private int ValidatedId => CamperId > 0 ? CamperId : throw new ArgumentException();
                public int Validate() => ValidatedId;
            }
            public sealed class BookingService
            {
                public int Book(BookingInput input) => input.Validate();
            }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Empty(report.Entries("parameterBagInput"));
    }

    [Fact]
    public async Task ImplementationInheritingInterfaceBehaviorFromBase_IsNotDiscardedAsStub()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            namespace App.Core;
            public interface IClock { DateTime Now(); }
            public class ClockBase { public DateTime Now() => DateTime.UtcNow; }
            public sealed class LiveClock : IClock { public DateTime Now() => DateTime.UtcNow; }
            public sealed class InheritedClock : ClockBase, IClock { }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Empty(report.Entries("oneImplementationInterface"));
    }

    [Fact]
    public async Task ParameterBag_MutatingCollectionArgument_IsNotCharged()
    {
        var app = new AdhocProject(
            "App.Core",
            """
            using System;
            using System.Collections.Generic;
            namespace App.Core;
            public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
            {
                public bool Apply(HashSet<int> selected) => selected.Add(CamperId);
            }
            public sealed class BookingService
            {
                public bool Book(BookingInput input, HashSet<int> seen) => input.Apply(seen);
            }
            """,
            []);

        var report = await AdhocProjects.ScoreAsync(app);

        Assert.Empty(report.Entries("parameterBagInput"));
    }
}
