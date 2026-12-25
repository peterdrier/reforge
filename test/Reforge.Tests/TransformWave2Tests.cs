using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Reforge.Commands;

namespace Reforge.Tests;

/// <summary>
/// The second wave of transforms — narrow-interface, extract-interface, inject, move-method — and
/// the guards they share with the first (new-file writes, the Razor and dynamic-call blockers),
/// over ad-hoc solutions on disk.
/// </summary>
public class TransformWave2Tests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // ---------------- New files ----------------

    private const string ZooSource = """
        namespace App;

        public class Zoo
        {
            public int Count() => 1;
        }
        """;

    [Fact]
    public async Task NewFile_DryRun_ShowsADevNullHeader_AndJsonMarksItCreated()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Zoo.cs", ZooSource)]));

        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "IZoo", null, false, null, Ct));

        Assert.Empty(report.CompileErrors);
        Assert.False(File.Exists(box.PathOf("App", "IZoo.cs")));
        var created = Assert.Single(report.Edits, e => e.Created);
        Assert.Equal("App/IZoo.cs", created.File);
        Assert.StartsWith("@@ -0,0 +1,", created.Diff);

        var (stdout, _) = Render("extract-interface", report, OutputFormat.Compact);
        Assert.Contains("--- /dev/null\n+++ App/IZoo.cs\n@@ -0,0 +1,", stdout);
        Assert.Contains("--- App/Zoo.cs\n+++ App/Zoo.cs\n", stdout);

        using var json = JsonDocument.Parse(Render("extract-interface", report, OutputFormat.Json).Stdout);
        var edits = json.RootElement.GetProperty("edits").EnumerateArray().ToList();
        Assert.True(edits.Single(e => e.GetProperty("file").GetString() == "App/IZoo.cs").GetProperty("created").GetBoolean());
        Assert.False(edits.Single(e => e.GetProperty("file").GetString() == "App/Zoo.cs").TryGetProperty("created", out _));
    }

    [Fact]
    public async Task NewFile_AWriteFailingAfterIt_DeletesItAgain()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Zoo.cs", ZooSource)]));
        var original = box.Bytes("App", "Zoo.cs");
        var writes = 0;

        // IZoo.cs sorts before Zoo.cs, so it is written first and the failure lands on Zoo.cs.
        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "IZoo", null, false, null, Ct), apply: true,
            write: (path, bytes) =>
            {
                if (++writes == 2) throw new IOException("disk full");
                File.WriteAllBytes(path, bytes);
            });

        Assert.False(report.Applied);
        Assert.Contains("disk full", report.Message);
        Assert.False(File.Exists(box.PathOf("App", "IZoo.cs")));
        Assert.Equal(original, box.Bytes("App", "Zoo.cs"));
    }

    [Fact]
    public async Task NewFile_ThatAppearedSincePlanning_IsNotOverwritten()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Zoo.cs", ZooSource)]));
        var plan = await ExtractInterfaceCommand.PlanAsync(box.Solution, "Zoo", "IZoo", null, false, null, Ct);
        File.WriteAllText(box.PathOf("App", "IZoo.cs"), "// mine\n");

        var report = await TransformRunner.ExecuteAsync(box.Solution, plan, apply: true, Ct);

        Assert.False(report.Applied);
        Assert.Contains("already exists", report.Message);
        Assert.Equal("// mine\n", File.ReadAllText(box.PathOf("App", "IZoo.cs")));
        Assert.Equal(N(ZooSource), box.Read("App", "Zoo.cs"));
    }

    // ---------------- Dynamic and Razor blockers ----------------

    [Fact]
    public async Task RemoveParameter_ADynamicCallOfTheSameName_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Store.cs", """
            namespace App;
            public class Store { public void Save(int id, string note) { System.Console.WriteLine(id); } }
            public class Client { public void Use(dynamic d, Store s) { s.Save(2, "b"); d.Save(1, "a"); } }
            """)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Store.Save", "note", Ct));

        Assert.Equal("Cannot remove 'note' from 'App.Store.Save(int, string)': a dynamic invocation at Store.cs:3 calls 'Save', which cannot be statically rewritten.",
            report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task Rename_APropertyADynamicReceiverNames_IsRefused_ButAPrivateOneIsNot()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Card.cs", """
            namespace App;
            public class Card { public string Title { get; set; } = ""; private int Hidden() => 1; public int Use() => Hidden(); }
            public class Shelf { public object Show(dynamic d) => d.Title; public object Peek(dynamic d) => d.Hidden(); }
            """)]));

        var title = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Card.Title", "Heading", Ct));
        var hidden = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Card.Hidden", "Secret", Ct));

        Assert.Equal("Cannot rename 'App.Card.Title': a dynamic member access at Card.cs:3 names 'Title', which cannot be statically rewritten.", title.Message);
        Assert.Null(hidden.Message);
        Assert.Single(hidden.Edits);
    }

    [Fact]
    public async Task MoveMethod_ADynamicCallOfTheSameName_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Math.cs", """
            namespace App;
            public static class Helpers { public static int Twice(int x) => x * 2; }
            public static class Numbers { }
            public class Use { public object Run(dynamic d) => d.Twice(3); }
            """)]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Helpers.Twice", "Numbers", Ct));

        Assert.Equal("Cannot move 'App.Helpers.Twice(int)': a dynamic invocation at Math.cs:4 calls 'Twice', which cannot be statically rewritten.", report.Message);
    }

    [Fact]
    public async Task MoveMethod_AMethodARazorViewNames_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("Web", [("Fmt.cs", """
            namespace Web;
            public static class Fmt { public static string Money(decimal d) => d.ToString(); }
            public static class Text { }
            """)]));
        File.WriteAllText(box.PathOf("Web", "Index.cshtml"), "@Web.Fmt.Money(1m)\n");

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Fmt.Money", "Text", Ct));

        Assert.StartsWith("Cannot move 'Web.Fmt.Money(decimal)': a Razor view in Web names 'Money'", report.Message);
    }

    // ---------------- narrow-interface ----------------

    private static SandboxProject Contracts() => new("Contracts", [("IReader.cs", "namespace Contracts;\npublic interface IReader { int Get(int id); }\n")]);

    private static SandboxProject Core() => new("Core", [("Store.cs", """
        namespace Core;
        public interface IStore : Contracts.IReader { void Put(int id); }
        public class Store : IStore { public int Get(int id) => id; public void Put(int id) { } }
        """)], References: ["Contracts"]);

    [Fact]
    public async Task NarrowInterface_RetypesFieldAndConstructor_AddingTheUsingAcrossProjects()
    {
        using var box = await Sandbox.CreateAsync(Contracts(), Core(), new SandboxProject("App", [("Report.cs", """
            using Core;

            namespace App;

            public class Report
            {
                private readonly IStore _store;
                public Report(IStore store) => _store = store;
                public int Build() => _store.Get(1);
            }
            """)], References: ["Contracts", "Core"]));

        var report = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Report", "IStore", "IReader", Ct), apply: true);

        Assert.True(report.Applied, report.Message);
        Assert.Equal(N("""
            using Contracts;
            using Core;

            namespace App;

            public class Report
            {
                private readonly IReader _store;
                public Report(IReader store) => _store = store;
                public int Build() => _store.Get(1);
            }
            """), box.Read("App", "Report.cs"));
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task NarrowInterface_RetypesPrimaryConstructorPropertiesAndTypeArguments()
    {
        using var box = await Sandbox.CreateAsync(Contracts(), Core(), new SandboxProject("App", [("Viewer.cs", """
            using Contracts;
            using Core;
            namespace App;
            public class Viewer(IStore store)
            {
                public IStore Store { get; } = store;
                public System.Lazy<IStore> Later { get; } = new(() => store);
                public int Peek() => Store.Get(1) + Later.Value.Get(2);
            }
            """)], References: ["Contracts", "Core"]));

        var report = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Viewer", "Core.IStore", "Contracts.IReader", Ct));

        Assert.Null(report.Message);
        Assert.Empty(report.CompileErrors);
        var diff = Assert.Single(report.Edits).Diff;
        Assert.Contains("+public class Viewer(IReader store)", diff);
        Assert.Contains("+    public IReader Store { get; } = store;", diff);
        Assert.Contains("+    public System.Lazy<IReader> Later { get; } = new(() => store);", diff);
    }

    [Fact]
    public async Task NarrowInterface_GenericInterfaces_KeepTheirTypeArguments()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Repo.cs", """
            namespace App;
            public interface IReadRepo<T> { T Find(int id); }
            public interface IRepo<T> : IReadRepo<T> { void Add(T item); }
            public class Order { }
            public class Lookup { private readonly IRepo<Order> _orders; public Lookup(IRepo<Order> orders) => _orders = orders; public Order Get() => _orders.Find(1); }
            public interface IOther { }
            """)]));

        var report = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Lookup", "IRepo", "IReadRepo", Ct));
        var arity = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Lookup", "IRepo", "IOther", Ct));

        Assert.Empty(report.CompileErrors);
        Assert.Contains("+public class Lookup { private readonly IReadRepo<Order> _orders; public Lookup(IReadRepo<Order> orders) => _orders = orders;",
            Assert.Single(report.Edits).Diff);
        Assert.Equal("'App.IRepo<T>' takes 1 type argument(s) and 'App.IOther' 0; the type arguments cannot carry over.", arity.Message);
    }

    [Fact]
    public async Task NarrowInterface_AWriteStillCalled_IsRefusedByTheCompileGate()
    {
        using var box = await Sandbox.CreateAsync(Contracts(), Core(), new SandboxProject("App", [("Writer.cs", """
            namespace App;
            public class Writer
            {
                private readonly Core.IStore _store;
                public Writer(Core.IStore store) => _store = store;
                public void Run() => _store.Put(1);
            }
            """)], References: ["Contracts", "Core"]));
        var before = box.Bytes("App", "Writer.cs");

        var report = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Writer", "IStore", "IReader", Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Equal("CS1061", Assert.Single(report.CompileErrors).Id);
        Assert.Contains("+    private readonly IReader _store;", Assert.Single(report.Edits).Diff);
        Assert.Equal(before, box.Bytes("App", "Writer.cs"));
    }

    [Fact]
    public async Task NarrowInterface_RefusesRedirectingAnExtensionCall()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Consumer.cs", """
            namespace App;
            public interface IRead { }
            public interface IWide : IRead { }
            public static class Extensions
            {
                public static int Pick(this IWide value) => 1;
                public static int Pick(this IRead value) => 2;
            }
            public class Consumer
            {
                public Consumer(IWide value) { System.Console.WriteLine(value.Pick()); }
            }
            """)]));
        var original = box.Bytes("App", "Consumer.cs");

        var report = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Consumer", "IWide", "IRead", Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Contains("would bind to", report.Message);
        Assert.Equal(original, box.Bytes("App", "Consumer.cs"));
    }

    [Fact]
    public async Task NarrowInterface_PreservesInterfaceDispatchAndInferredTypeArguments()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Consumer.cs", """
            namespace App;
            public interface IRead { int Get(); }
            public interface IWide { int Get(); void Put(); }
            public interface IRepo : IRead { void Put(); }
            public class Store : IWide, IRead
            {
                int IWide.Get() => 1;
                int IRead.Get() => 2;
                public void Put() {}
            }
            public class Consumer(IWide store)
            {
                public int Read() => store.Get();
            }
            public class GenericConsumer(IRepo repo)
            {
                private static string Identify<T>(T value) => typeof(T).Name;
                public string Read() => Identify(repo);
            }
            """)]));
        var original = box.Bytes("App", "Consumer.cs");
        foreach (var (consumer, from) in new[] { ("Consumer", "IWide"), ("GenericConsumer", "IRepo") })
        {
            var report = await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, consumer, from, "IRead", Ct), apply: true);
            Assert.False(report.Applied);
            Assert.Contains("would bind to", report.Message);
            Assert.Equal(original, box.Bytes("App", "Consumer.cs"));
        }
    }

    [Fact]
    public async Task NarrowInterface_Refusals()
    {
        using var box = await Sandbox.CreateAsync(Contracts(), Core(), new SandboxProject("App", [("Idle.cs", """
            namespace App;
            public class Idle { public int X; }
            """)], References: ["Contracts", "Core"]));

        Assert.Equal("'App.Idle' holds no constructor parameter, primary constructor parameter, field or property typed as 'Core.IStore'.",
            (await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Idle", "IStore", "IReader", Ct))).Message);
        Assert.Equal("'Core.IStore' and 'Core.IStore' are the same interface.",
            (await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Idle", "IStore", "Core.IStore", Ct))).Message);
        Assert.Equal("'Core.Store' is not an interface.",
            (await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Idle", "IStore", "Core.Store", Ct))).Message);
        Assert.Equal("Symbol 'INope' not found.",
            (await RunAsync(box, s => NarrowInterfaceCommand.PlanAsync(s, "Idle", "INope", "IReader", Ct))).Message);
    }

    // ---------------- extract-interface ----------------

    [Fact]
    public async Task ExtractInterface_CopiesPublicInstanceSignatures_IntoANewFile_AndImplementsIt()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", """
            using System.Threading;
            using System.Threading.Tasks;

            namespace App;

            public class Base { }

            public class Greeter : Base
            {
                /// <summary>Says hi.</summary>
                [System.Obsolete("old")]
                [System.ComponentModel.Description("d")]
                public string Hello(string name = "x") => "hi " + name;
                public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(1);
                public bool TryGet(int key, out string value, ref int hits, in int seed, params int[] rest) { value = ""; return true; }
                public T Pick<T>(T a) where T : class => a;
                public static void Util() { }
                private void Hidden() { }
                public override string ToString() => "g";
            }
            """)]));

        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Greeter", "IGreeter", null, false, null, Ct), apply: true);

        Assert.True(report.Applied, report.Message);
        Assert.Equal(N("""
            using System.Threading;
            using System.Threading.Tasks;

            namespace App;

            public interface IGreeter
            {
                /// <summary>Says hi.</summary>
                [System.Obsolete("old")]
                string Hello(string name = "x");

                Task<int> CountAsync(CancellationToken ct = default);

                bool TryGet(int key, out string value, ref int hits, in int seed, params int[] rest);

                T Pick<T>(T a)
                    where T : class;
            }

            """), box.Read("App", "IGreeter.cs"));
        Assert.Contains("public class Greeter : Base, IGreeter\n{", box.Read("App", "Greeter.cs"));
    }

    [Fact]
    public async Task ExtractInterface_Methods_TakesOnlyThoseNamed_AndRefusesAnUnknownOne()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Svc.cs", """
            namespace App
            {
                internal class Svc
                {
                    public int A() => 1;
                    public int B() => 2;
                    public int C() => 3;
                }
            }
            """)]));

        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Svc", "ISvc", ["A", "C"], false, null, Ct));
        var unknown = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Svc", "ISvc", ["A", "Z"], false, null, Ct));

        Assert.Empty(report.CompileErrors);
        var created = Assert.Single(report.Edits, e => e.Created).Diff;
        Assert.Equal("@@ -0,0 +1,8 @@\n+namespace App\n+{\n+    internal interface ISvc\n+    {\n+        int A();\n+        int C();\n+    }\n+}\n", created);
        Assert.Contains("+    internal class Svc : ISvc", report.Edits.Single(e => !e.Created).Diff);
        Assert.Equal("'App.Svc' has no public instance method 'Z'. Its public instance methods: A, B, C.", unknown.Message);
    }

    [Fact]
    public async Task ExtractInterface_ReadOnly_KeepsOnlyTheReads()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Ledger.cs", """
            using System.Collections.Generic;
            namespace App;
            public class Ledger
            {
                private readonly List<int> _items = new();
                public int Count() => _items.Count;
                public int Find(int index) => _items[index];
                public void Add(int item) => _items.Add(item);
                public void Clear() { _items.Clear(); }
            }
            """)]));

        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Ledger", "ILedgerReader", null, true, null, Ct));
        var named = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Ledger", "ILedgerReader", ["Count", "Add"], true, null, Ct));

        Assert.Empty(report.CompileErrors);
        var created = Assert.Single(report.Edits, e => e.Created).Diff;
        Assert.Contains("+    int Count();\n+    int Find(int index);\n+}", created);
        Assert.DoesNotContain("Add", created);
        Assert.Equal("--read-only: App.Ledger.Add(int) write(s) state.", named.Message);
    }

    [Fact]
    public async Task ExtractInterface_GenericClass_CarriesTheTypeParametersItsMethodsUse()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Repo.cs", """
            namespace App;
            public class Repo<T, TUnused>
                where T : class
            {
                public T? Find(int id) => null;
            }
            """)]));

        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Repo", "IRepo", null, false, null, Ct));

        Assert.Empty(report.CompileErrors);
        Assert.Contains("+public interface IRepo<T> where T : class\n+{\n+    T? Find(int id);\n+}", Assert.Single(report.Edits, e => e.Created).Diff);
        Assert.Contains("+public class Repo<T, TUnused> : IRepo<T>\n", report.Edits.Single(e => !e.Created).Diff);
    }

    [Fact]
    public async Task ExtractInterface_File_PlacesItThere_AndRefusesBadPathsAndNames()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Zoo.cs", ZooSource)]));
        Directory.CreateDirectory(box.PathOf("App", "Contracts"));

        var placed = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "IZoo", null, false, box.PathOf("App", Path.Combine("Contracts", "IZoo.cs")), Ct));
        Assert.Empty(placed.CompileErrors);
        Assert.Equal("App/Contracts/IZoo.cs", Assert.Single(placed.Edits, e => e.Created).File);

        Assert.EndsWith("is outside App.csproj's directory, so the project would not compile it.",
            (await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "IZoo", null, false, Path.Combine(box.Dir, "IZoo.cs"), Ct))).Message);
        Assert.EndsWith("does not exist.",
            (await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "IZoo", null, false, box.PathOf("App", Path.Combine("Nope", "IZoo.cs")), Ct))).Message);
        Assert.EndsWith("Zoo.cs already exists.",
            (await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "IZoo", null, false, box.PathOf("App", "Zoo.cs"), Ct))).Message);
        Assert.Equal("'App.Zoo' already exists.",
            (await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "Zoo", null, false, null, Ct))).Message);
        Assert.Equal("'1Zoo' is not a valid C# identifier.",
            (await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Zoo", "1Zoo", null, false, null, Ct))).Message);
    }

    // ---------------- inject ----------------

    private static SandboxProject Deps() => new("Deps", [("Deps.cs", """
        namespace Deps;
        public interface IOrderReadService { int Count(); }
        public interface IClock { }
        """)]);

    [Fact]
    public void Inject_DefaultParameterName_DropsAnInterfacesI()
    {
        var compilation = CSharpCompilation.Create("N", [CSharpSyntaxTree.ParseText("interface IOrderReadService { } class OrderContext { } interface Item { } interface IO { }")]);
        string Name(string type) => InjectCommand.DefaultParameterName(compilation.GetTypeByMetadataName(type)!);

        Assert.Equal("orderReadService", Name("IOrderReadService"));
        Assert.Equal("orderContext", Name("OrderContext"));
        Assert.Equal("item", Name("Item"));
        Assert.Equal("o", Name("IO"));
    }

    [Fact]
    public async Task Inject_PrimaryConstructor_AppendsTheParameter_AndAddsTheUsing()
    {
        using var box = await Sandbox.CreateAsync(Deps(), new SandboxProject("App", [("Svc.cs", """
            namespace App;

            public class Svc(
                int seed,
                string name)
            {
                public string Show() => name + seed;
            }
            """)], References: ["Deps"]));

        var report = await RunAsync(box, s => InjectCommand.PlanAsync(s, "Svc", "IOrderReadService", null, null, Ct), apply: true);

        Assert.True(report.Applied, report.Message);
        Assert.Equal(N("""
            using Deps;

            namespace App;

            public class Svc(
                int seed,
                string name,
                IOrderReadService orderReadService)
            {
                public string Show() => name + seed;
            }
            """), box.Read("App", "Svc.cs"));
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task Inject_ExplicitConstructor_AddsParameterFieldAndAssignment()
    {
        using var box = await Sandbox.CreateAsync(Deps(), new SandboxProject("App", [("Svc.cs", """
            using Deps;
            namespace App;
            public class Svc
            {
                private readonly int _seed;

                public Svc(int seed)
                {
                    _seed = seed;
                }

                public int Seed => _seed;
            }
            """)], References: ["Deps"]));

        var report = await RunAsync(box, s => InjectCommand.PlanAsync(s, "Svc", "Deps.IOrderReadService", "_orders", "orders", Ct), apply: true);

        Assert.True(report.Applied, report.Message);
        Assert.Equal(N("""
            using Deps;
            namespace App;
            public class Svc
            {
                private readonly int _seed;
                private readonly IOrderReadService _orders;

                public Svc(int seed, IOrderReadService orders)
                {
                    _orders = orders;
                    _seed = seed;
                }

                public int Seed => _seed;
            }
            """), box.Read("App", "Svc.cs"));
    }

    [Fact]
    public async Task Inject_ExpressionBodiedConstructor_BecomesABlock()
    {
        using var box = await Sandbox.CreateAsync(Deps(), new SandboxProject("App", [("Builder.cs", """
            using Deps;
            namespace App;
            public sealed class Builder
            {
                private readonly IClock _clock;
                public Builder(IClock clock) => _clock = clock;
            }
            """)], References: ["Deps"]));

        var report = await RunAsync(box, s => InjectCommand.PlanAsync(s, "Builder", "IOrderReadService", null, null, Ct));

        Assert.Empty(report.CompileErrors);
        Assert.Contains(N("""
             {
                 private readonly IClock _clock;
            -    public Builder(IClock clock) => _clock = clock;
            +    private readonly IOrderReadService _orderReadService;
            +    public Builder(IClock clock, IOrderReadService orderReadService)
            +    {
            +        _clock = clock;
            +        _orderReadService = orderReadService;
            +    }
             }
            """), Assert.Single(report.Edits).Diff);
    }

    [Fact]
    public async Task Inject_ImplicitConstructor_AddsAFieldAndAConstructor()
    {
        using var box = await Sandbox.CreateAsync(Deps(), new SandboxProject("App", [("Svc.cs", """
            using Deps;
            namespace App;
            public abstract class Svc
            {
                public int Seed => 1;
            }
            """)], References: ["Deps"]));

        var report = await RunAsync(box, s => InjectCommand.PlanAsync(s, "Svc", "IClock", null, null, Ct), apply: true);

        Assert.True(report.Applied, report.Message);
        Assert.Equal(N("""
            using Deps;
            namespace App;
            public abstract class Svc
            {
                private readonly IClock _clock;

                protected Svc(IClock clock)
                {
                    _clock = clock;
                }

                public int Seed => 1;
            }
            """), box.Read("App", "Svc.cs"));
    }

    [Fact]
    public async Task Inject_ADirectConstructionThatWouldBreak_IsRefusedByTheCompileGate()
    {
        using var box = await Sandbox.CreateAsync(Deps(), new SandboxProject("App", [("Svc.cs", """
            namespace App;
            public class Svc { }
            public class Maker { public Svc Make() => new Svc(); }
            """)], References: ["Deps"]));

        var report = await RunAsync(box, s => InjectCommand.PlanAsync(s, "Svc", "IClock", null, null, Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Equal("CS7036", Assert.Single(report.CompileErrors).Id);
    }

    [Fact]
    public async Task Inject_Refusals()
    {
        using var box = await Sandbox.CreateAsync(Deps(), new SandboxProject("App", [("Shapes.cs", """
            using Deps;
            namespace App;
            public class Held(IClock clock) { public IClock Clock => clock; }
            public class Two { public Two() { } public Two(int x) { } }
            public static class Static { }
            public record Point(int X);
            public class Named { public int orderReadService; }
            public class Primary(int x) { public int X => x; }
            """)], References: ["Deps"]));

        Assert.Equal("'App.Held' already holds 'Deps.IClock' as constructor parameter 'clock'.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Held", "IClock", null, null, Ct))).Message);
        Assert.Equal("'App.Two' has multiple constructors (App.Two.Two(), App.Two.Two(int)); specify which constructor or refactor manually.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Two", "IClock", null, null, Ct))).Message);
        Assert.Equal("'App.Static' is not a non-static class.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Static", "IClock", null, null, Ct))).Message);
        Assert.Equal("'App.Point' is a positional record; a parameter there would be a public property, not a dependency.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Point", "IClock", null, null, Ct))).Message);
        Assert.Equal("'App.Named' already has a member or constructor parameter named 'orderReadService'. Pass --param.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Named", "IOrderReadService", null, null, Ct))).Message);
        Assert.Equal("--field does not apply: 'App.Primary' has a primary constructor, whose parameter is the field.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Primary", "IClock", "_c", null, Ct))).Message);
        Assert.Equal("'class' is a C# keyword.",
            (await RunAsync(box, s => InjectCommand.PlanAsync(s, "Primary", "IClock", null, "class", Ct))).Message);
    }

    // ---------------- move-method ----------------

    [Fact]
    public async Task MoveMethod_StaticHelperAcrossFiles_RewritesEveryUse_AndQualifiesWhatItLeavesBehind()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("Helpers.cs", """
                namespace App;

                public static class Helpers
                {
                    public static int Total(int[] xs) => xs.Length * Rate + Bonus();

                    public const int Rate = 2;
                    private static int Bonus() => 1;
                    public static int Twice(int[] xs) => Total(xs) * 2;
                }
                """),
            ("Order.cs", """
                namespace App;

                public class Order
                {
                    public int[] Lines { get; } = [];
                }
                """),
            ("Use.cs", """
                namespace App;

                /// <summary>Uses <see cref="Helpers.Total"/>.</summary>
                public class Use
                {
                    public int Run(Order o) => Helpers.Total(o.Lines);
                    public System.Func<int[], int> Group => Helpers.Total;
                    public string Name => nameof(Helpers.Total);
                }
                """)
        ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Helpers.Total", "Order", Ct));

        // Bonus is private to Helpers, so the gate refuses until it is opened up.
        Assert.Contains(report.CompileErrors, e => e.Id == "CS0122");
        File.WriteAllText(box.PathOf("App", "Helpers.cs"), box.Read("App", "Helpers.cs").Replace("private static int Bonus", "internal static int Bonus"));
        box.Reload();

        report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Helpers.Total", "Order", Ct), apply: true);

        Assert.True(report.Applied, report.Message + string.Join("; ", report.CompileErrors));
        Assert.Equal(N("""
            namespace App;

            public static class Helpers
            {
                public const int Rate = 2;
                internal static int Bonus() => 1;
                public static int Twice(int[] xs) => Order.Total(xs) * 2;
            }
            """), box.Read("App", "Helpers.cs"));
        Assert.Equal(N("""
            namespace App;

            public class Order
            {
                public int[] Lines { get; } = [];

                public static int Total(int[] xs) => xs.Length * Helpers.Rate + Helpers.Bonus();
            }
            """), box.Read("App", "Order.cs"));
        Assert.Equal(N("""
            namespace App;

            /// <summary>Uses <see cref="Order.Total"/>.</summary>
            public class Use
            {
                public int Run(Order o) => Order.Total(o.Lines);
                public System.Func<int[], int> Group => Order.Total;
                public string Name => nameof(Order.Total);
            }
            """), box.Read("App", "Use.cs"));
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task MoveMethod_AcrossProjects_ImportsWhatTheBodyAndTheCallersNeed()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Models", [("Money.cs", """
                namespace Models;
                public class Money
                {
                    public Money(decimal amount) => Amount = amount;
                    public decimal Amount { get; }
                }
                """)]),
            new SandboxProject("Core", [("MoneyMath.cs", """
                using System.Linq;
                using Models;
                namespace Core;
                public static class MoneyMath
                {
                    public static Money Sum(Money[] items) => new Money(items.Sum(i => i.Amount));
                }
                """)], References: ["Models"]),
            new SandboxProject("App", [("Till.cs", """
                using Core;
                namespace App;
                public class Till { public decimal Total(Models.Money[] m) => MoneyMath.Sum(m).Amount; }
                """)], References: ["Core", "Models"]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "MoneyMath.Sum", "Money", Ct), apply: true);

        Assert.True(report.Applied, report.Message + string.Join("; ", report.CompileErrors));
        Assert.Equal(N("""
            using System.Linq;

            namespace Models;
            public class Money
            {
                public Money(decimal amount) => Amount = amount;
                public decimal Amount { get; }

                public static Money Sum(Money[] items) => new Money(items.Sum(i => i.Amount));
            }
            """), box.Read("Models", "Money.cs"));
        Assert.Equal(N("""
            using Core;
            using Models;
            namespace App;
            public class Till { public decimal Total(Models.Money[] m) => Money.Sum(m).Amount; }
            """), box.Read("App", "Till.cs"));
        Assert.Contains("public static class MoneyMath\n{\n}", box.Read("Core", "MoneyMath.cs"));
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task MoveMethod_ExtensionMethod_KeepsReducedCalls_AndImportsItsNewNamespace()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("Old.cs", "namespace App.Old;\npublic static class OldExt { public static int Twice(this int x) => x * 2; }\n"),
            ("New.cs", "namespace App.New;\npublic static class NewExt { }\n"),
            ("Use.cs", "using App.Old;\nnamespace App;\npublic class Use { public int Run() => 3.Twice(); }\n")
        ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "OldExt.Twice", "NewExt", Ct));
        var notStatic = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "OldExt.Twice", "Use", Ct));

        Assert.Empty(report.CompileErrors);
        Assert.Equal("@@ -1,2 +1,3 @@\n+using App.New;\n using App.Old;\n namespace App;\n",
            report.Edits.Single(e => e.File == "App/Use.cs").Diff);
        Assert.Equal("Cannot move 'App.Old.OldExt.Twice(int)': an extension method must live in a non-nested static class, and 'App.Use' is not one.", notStatic.Message);
    }

    [Fact]
    public async Task MoveMethod_WithinOneFile_ToANestedTypeOfTheSameName_QualifiesTheSourceFully()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Math.cs", """
            namespace App;
            public static class Helpers
            {
                public const int Rate = 2;
                public static int Scale(int x) => x * Rate;
            }
            public class Numbers
            {
                public class Helpers { }
                public int Use() => App.Helpers.Scale(3);
            }
            """)]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "App.Helpers.Scale", "Numbers", Ct), apply: true);

        Assert.True(report.Applied, report.Message + string.Join("; ", report.CompileErrors));
        Assert.Equal(N("""
            namespace App;
            public static class Helpers
            {
                public const int Rate = 2;
            }
            public class Numbers
            {
                public class Helpers { }
                public int Use() => Numbers.Scale(3);

                public static int Scale(int x) => x * global::App.Helpers.Rate;
            }
            """), box.Read("App", "Math.cs"));
    }

    [Fact]
    public async Task MoveMethod_MovesConditionalBodyWhenTheDestinationSelectsTheSameBranch()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("Source.cs", """
                #define ENABLED
                public static class Source
                {
                    public static int Pick()
                    {
                #if ENABLED
                        return 1;
                #else
                        return 2;
                #endif
                    }
                }
                """),
            ("Destination.cs", "#define ENABLED\npublic static class Destination { }\n"),
            ("Caller.cs", "public class Caller { public int Get() => Source.Pick(); }\n")
        ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.Pick", "Destination", Ct), apply: true);

        Assert.True(report.Applied, report.Message);
        Assert.Contains("#if ENABLED", box.Read("App", "Destination.cs"));
        Assert.Contains("Destination.Pick()", box.Read("App", "Caller.cs"));
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task MoveMethod_CannotCrossAConditionalBoundaryEvenWithoutCallers()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Source.cs", """
            #if !OTHER_BUILD
            public static class Source { public static int Pick() => 5; }
            public static class Within { }
            #endif
            public static class Outside { public static int Neighbor() => 9; }
            """)]));
        var original = box.Bytes("App", "Source.cs");
        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.Pick", "Outside", Ct), apply: true);
        Assert.False(report.Applied);
        Assert.Contains("conditional compilation boundary", report.Message);
        Assert.Equal(original, box.Bytes("App", "Source.cs"));

        var safe = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.Pick", "Within", Ct), apply: true);
        Assert.True(safe.Applied, safe.Message);
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task MoveMethod_InstanceMethods_AreRefusedWithWhatTiesThem()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Svc.cs", """
            namespace App;
            public class Svc
            {
                private int _count;
                public int Next() => ++_count + Step;
                public int Step => 1;
                public int Pure(int x) => x + 1;
            }
            public class Other { }
            """)]));

        Assert.Equal("Cannot move instance method 'App.Svc.Next()': it uses instance state of Svc (Step, _count). Pass what it needs as parameters and make it static first.",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Svc.Next", "Other", Ct))).Message);
        Assert.Equal("Cannot move instance method 'App.Svc.Pure(int)': make it static first (it uses no instance state of Svc), then move it.",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Svc.Pure", "Other", Ct))).Message);
    }

    [Fact]
    public async Task MoveMethod_ACallThatWouldChangeOverload_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Fmt.cs", """
            namespace App;
            public static class From { public static string Show(string s) => s; }
            public static class To { public static string Show(object o) => "o"; }
            public class Use { public string Run() => To.Show("x"); }
            """)]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "From.Show", "To", Ct));

        Assert.Equal("Cannot move 'App.From.Show(string)': the existing call at Fmt.cs:4 would silently redirect to the moved method.", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task MoveMethod_ANameThatWouldMeanSomethingElseInItsNewPlace_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("A.cs", "namespace App.A;\npublic class Item { public int N; }\npublic static class Maker { public static int Make() => new Item().N; }\n"),
            ("B.cs", "namespace App.B;\npublic class Item { public int N; }\npublic static class Home { }\n")
        ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Maker.Make", "Home", Ct));

        Assert.Equal("Cannot move 'App.A.Maker.Make()': in its new place 'Item' (from A.cs:3) would mean App.B.Item instead of App.A.Item.", report.Message);
    }

    [Fact]
    public async Task MoveMethod_Refusals()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Code.cs", """
            namespace App;
            public static class Src { public static int F(int x) => x; public static int G() => 1; }
            public class Dst { public static int F(int y) => y; public int G; }
            public class Gen<T> { public static int H() => 1; }
            public interface INope { }
            """)]));

        Assert.Equal("Cannot move 'App.Src.F(int)': 'App.Dst' already declares App.Dst.F(int).",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Src.F", "Dst", Ct))).Message);
        Assert.Equal("Cannot move 'App.Src.G()': 'App.Dst' already has a field named 'G'.",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Src.G", "Dst", Ct))).Message);
        Assert.Equal("Cannot move 'App.Gen<T>.H()': 'App.Gen<T>' is generic, and its callers name type arguments the target does not take.",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Gen.H", "Dst", Ct))).Message);
        Assert.Equal("Cannot move 'App.Src.G()': it is already declared in 'App.Src'.",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Src.G", "Src", Ct))).Message);
        Assert.Equal("'App.INope' is not a class or struct declared in this solution.",
            (await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Src.G", "INope", Ct))).Message);
    }

    [Fact]
    public async Task ExtractInterface_WhenDefaultCompileItemsDisabled_IsRefused()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Svc.cs" />
              </ItemGroup>
            </Project>
            """;
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Svc.cs", "namespace App;\npublic class Svc { public int Run() => 1; }\n")], Csproj: csproj));

        var report = await RunAsync(box, s => ExtractInterfaceCommand.PlanAsync(s, "Svc", "ISvc", null, false, null, Ct));

        Assert.Contains("MSBuild", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task MoveMethod_RedirectingInheritedCompetingOverload_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Types.cs", """
                namespace App;
                public class Base { public static int F(object x) => 1; }
                public class Target : Base { }
                public static class Source { public static int F(string x) => 2; }
                public class Caller { public int Call() => Target.F("x"); }
                """)]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.F", "Target", Ct));

        Assert.NotNull(report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task MoveMethod_WithExplicitStaticConstructor_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Types.cs", """
                namespace App;
                public static class Source
                {
                    public static int Ready;
                    static Source() { Ready = 1; }
                    public static int Ping() => 42;
                }
                public static class Target { }
                """)]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.Ping", "Target", Ct));

        Assert.Contains("static constructor", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task MoveMethod_ExtensionRedirectingAnotherExtensionInTargetNamespace_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [
                ("Src.cs", """
                    namespace SourceNs;
                    public static class StringExt { public static int F(this string s) => 1; }
                    """),
                ("Dst.cs", """
                    namespace TargetNs;
                    public static class TargetExt { }
                    public static class ObjectExt { public static int F(this object o) => 2; }
                    public class Caller { public int Call() => "x".F(); }
                    """)
            ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "StringExt.F", "TargetExt", Ct));

        Assert.NotNull(report.Message);
        Assert.Empty(report.Edits);
    }

    // `"x".Pick()` binds Wide.Picks today; importing the other namespace would hand it the closer string overload.
    private static string Picks(string imported) => $$"""
        namespace Wide { public static class Picks { public static int Pick(this object o) => 1; } }
        namespace {{imported}} { public static class Narrow { public static int Pick(this string s) => 2; } }
        """;

    [Fact]
    public async Task MoveMethod_AUsingAddedForTheBody_ThatWouldRebindAnUnrelatedCall_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [
                ("Lib.cs", Picks("Types")),
                ("Widget.cs", "namespace Types { public class Widget { public int Width = 3; } }"),
                ("Src.cs", "using Types; namespace Old { public static class Source { public static int Size(Widget w) => w.Width; } }"),
                ("Dst.cs", """
                    using Wide;
                    namespace New { public static class Target { } public class Other { public int Call() => "x".Pick(); } }
                    """)
            ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.Size", "New.Target", Ct));

        Assert.Contains("Pick", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task MoveMethod_AUsingAddedForACaller_ThatWouldRebindAnUnrelatedCall_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [
                ("Lib.cs", Picks("New")),
                ("Src.cs", "namespace Old { public static class Source { public static int Size() => 1; } }"),
                ("Dst.cs", "namespace New { public static class Target { } }"),
                ("Caller.cs", """
                    using Old;
                    using Wide;
                    namespace Calls { public class Caller { public int Call() => Source.Size() + "x".Pick(); } }
                    """)
            ]));

        var report = await RunAsync(box, s => MoveMethodCommand.PlanAsync(s, "Source.Size", "New.Target", Ct));

        Assert.Contains("Pick", report.Message);
        Assert.Empty(report.Edits);
    }

    // ---------------- Helpers ----------------

    private static async Task<TransformReport> RunAsync(Sandbox box, Func<Solution, Task<TransformResult>> plan,
        bool apply = false, Action<string, byte[]>? write = null) =>
        await TransformRunner.ExecuteAsync(box.Solution, await plan(box.Solution), apply, Ct, write);

    private static string N(string text) => text.Replace("\r\n", "\n");

    private static (string Stdout, string Stderr) Render(string command, TransformReport report, OutputFormat format)
    {
        var stdout = new StringWriter { NewLine = "\n" };
        var stderr = new StringWriter { NewLine = "\n" };
        TransformRunner.Write(command, report, apply: false, format, stdout, stderr);
        return (stdout.ToString().Replace("\r\n", "\n"), stderr.ToString());
    }
}

/// <summary>Dry runs of the second-wave transforms against the MSBuild-loaded sample solution.</summary>
[Collection("SampleSolution")]
public class TransformWave2SampleSolutionTests(SampleSolutionFixture fixture)
{
    [Fact]
    public async Task NarrowInterface_CampReportBuilder_ToTheReadInterface_CompilesWithoutWriting()
    {
        var path = fixture.Solution.Projects.SelectMany(p => p.Documents)
            .First(d => d.FilePath!.EndsWith("ReportingSection.cs", StringComparison.Ordinal)).FilePath!;
        var before = File.ReadAllText(path);

        var plan = await NarrowInterfaceCommand.PlanAsync(fixture.Solution, "CampReportBuilder", "ICampSectionService", "ICampServiceRead", CancellationToken.None);
        var report = await TransformRunner.ExecuteAsync(fixture.Solution, plan, apply: false, CancellationToken.None);

        Assert.Null(report.Message);
        Assert.Empty(report.CompileErrors);
        var diff = Assert.Single(report.Edits).Diff.Replace("\r\n", "\n");
        Assert.Contains("+    private readonly ICampServiceRead _camp;\n+    public CampReportBuilder(ICampServiceRead camp) => _camp = camp;", diff);
        Assert.DoesNotContain("CampDelegator", diff);
        Assert.Equal(before, File.ReadAllText(path));
    }
}
