using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Reforge.Commands;

namespace Reforge.Tests;

/// <summary>
/// The transform pipeline (<see cref="TransformRunner"/>) and the four transforms, over ad-hoc
/// solutions whose sources and csproj files live in a temp directory, so dry runs and
/// <c>--apply</c> can be checked against the bytes on disk.
/// </summary>
public class TransformTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // ---------------- Diff ----------------

    [Fact]
    public void UnifiedDiff_ShowsAChangeWithTwoLinesOfContext()
    {
        var diff = TransformRunner.UnifiedDiff("a\nb\nc\nd\ne\nf\ng\n", "a\nb\nc\nD\ne\nf\ng\n");

        Assert.Equal("@@ -2,5 +2,5 @@\n b\n c\n-d\n+D\n e\n f\n", diff);
    }

    [Fact]
    public void UnifiedDiff_DistantChangesGetTheirOwnHunks_NearOnesShareOne()
    {
        var old = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line{i}")) + "\n";
        var changed = old.Replace("line2\n", "LINE2\n").Replace("line18\n", "LINE18\n").Replace("line20\n", "LINE20\n");

        var diff = TransformRunner.UnifiedDiff(old, changed);

        Assert.Equal(
            "@@ -1,4 +1,4 @@\n line1\n-line2\n+LINE2\n line3\n line4\n" +
            "@@ -16,5 +16,5 @@\n line16\n line17\n-line18\n+LINE18\n line19\n-line20\n+LINE20\n", diff);
    }

    [Fact]
    public void UnifiedDiff_DeletionAndInsertion_CountLinesOnEachSide()
    {
        Assert.Equal("@@ -1,3 +1,2 @@\n a\n-b\n c\n", TransformRunner.UnifiedDiff("a\nb\nc\n", "a\nc\n"));
        Assert.Equal("@@ -1,2 +1,3 @@\n a\n+b\n c\n", TransformRunner.UnifiedDiff("a\nc", "a\nb\nc"));
        Assert.Equal("", TransformRunner.UnifiedDiff("same\r\n", "same\n"));
    }

    [Theory]
    [InlineData("a\r\nb\r\n", "a\r\nx\ny\r\n", "a\r\nx\r\ny\r\n")]
    [InlineData("a\nb\n", "a\nx\r\ny\n", "a\nx\ny\n")]
    [InlineData("a\r\nb\n", "a\nx\r\n", "a\nx\r\n")]
    public void MatchLineEndings_FollowsAUniformFile_AndLeavesAMixedOneAlone(string old, string edited, string expected) =>
        Assert.Equal(expected, TransformRunner.MatchLineEndings(old, edited));

    // ---------------- Dry run, JSON, apply ----------------

    private const string RenameSource = """
        namespace App;

        public class Greeter
        {
            public string Old() => "hi";
            public string Twice() => Old() + Old();
        }
        """;

    [Fact]
    public async Task DryRun_LeavesDiskUntouched_AndReportsTheDiff()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", RenameSource)]));
        var before = box.Bytes("App", "Greeter.cs");

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Greeter.Old", "New", Ct), apply: false);

        Assert.Equal(0, report.ExitCode);
        Assert.False(report.Applied);
        Assert.Equal(before, box.Bytes("App", "Greeter.cs"));
        var edit = Assert.Single(report.Edits);
        Assert.Equal("App/Greeter.cs", edit.File);
        Assert.Equal(
            "@@ -3,5 +3,5 @@\n public class Greeter\n {\n" +
            "-    public string Old() => \"hi\";\n-    public string Twice() => Old() + Old();\n" +
            "+    public string New() => \"hi\";\n+    public string Twice() => New() + New();\n }\n", edit.Diff);

        var (stdout, _) = Render("rename", report, OutputFormat.Compact);
        Assert.StartsWith("1 file(s) would change (dry run; --apply writes them).", stdout);
        Assert.Contains("--- App/Greeter.cs\n+++ App/Greeter.cs\n@@ -3,5 +3,5 @@", stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task DryRun_Json_CarriesEditsAndAnEmptyErrorList()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", RenameSource)]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Greeter.Old", "New", Ct), apply: false);
        var (stdout, stderr) = Render("rename", report, OutputFormat.Json);

        Assert.Equal("", stderr);
        using var json = JsonDocument.Parse(stdout);
        var root = json.RootElement;
        Assert.Equal("rename", root.GetProperty("command").GetString());
        Assert.False(root.GetProperty("applied").GetBoolean());
        Assert.Equal(1, root.GetProperty("filesChanged").GetInt32());
        var edit = Assert.Single(root.GetProperty("edits").EnumerateArray());
        Assert.Equal("App/Greeter.cs", edit.GetProperty("file").GetString());
        Assert.Contains("+    public string New() => \"hi\";", edit.GetProperty("diff").GetString());
        Assert.DoesNotContain("\\u0022", stdout);
        Assert.Equal(0, root.GetProperty("compileErrors").GetArrayLength());
        Assert.False(root.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Apply_PreservesCrlfAndBom_AndTheResultCompiles()
    {
        using var box = await Sandbox.CreateAsync(eol: "\r\n", bom: true, new SandboxProject("App", [("Greeter.cs", RenameSource)]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Greeter.Old", "New", Ct), apply: true);

        Assert.True(report.Applied);
        Assert.Equal(0, report.ExitCode);
        var bytes = box.Bytes("App", "Greeter.cs");
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Equal(N(RenameSource).Replace("Old()", "New()").Replace("\n", "\r\n"), text);
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task Apply_PreservesLf_WithoutAddingABom()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", RenameSource)]));
        var sentinel = box.PathOf("App", "Greeter.cs.reforge-tmp");
        byte[] sentinelBytes = [0x00, 0xFE, 0x45];
        File.WriteAllBytes(sentinel, sentinelBytes);

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Greeter.Old", "New", Ct), apply: true);

        Assert.True(report.Applied);
        Assert.Equal(N(RenameSource).Replace("Old()", "New()"), File.ReadAllText(box.PathOf("App", "Greeter.cs")));
        Assert.NotEqual(0xEF, box.Bytes("App", "Greeter.cs")[0]);
        Assert.Equal(sentinelBytes, File.ReadAllBytes(sentinel));
    }

    [Fact]
    public async Task Apply_RefusesAFileChangedSinceLoad_AndWritesNothing()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", RenameSource)]));
        var changedOnDisk = N(RenameSource) + "\n// edited by someone else\n";
        File.WriteAllText(box.PathOf("App", "Greeter.cs"), changedOnDisk);

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Greeter.Old", "New", Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Equal(1, report.ExitCode);
        Assert.Contains("changed on disk", report.Message);
        Assert.Equal(changedOnDisk, File.ReadAllText(box.PathOf("App", "Greeter.cs")));
    }

    [Fact]
    public async Task Apply_AWriteFailingPartway_RestoresTheFilesAlreadyWritten()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("A.cs", "namespace App;\npublic class Widget { }\n"),
            ("B.cs", "namespace App;\npublic class User { public Widget W = new Widget(); }\n")
        ]));
        var originals = new[] { box.Bytes("App", "A.cs"), box.Bytes("App", "B.cs") };
        var sentinel = box.PathOf("App", "A.cs.reforge-tmp");
        byte[] sentinelBytes = [0x00, 0xFE, 0x45];
        File.WriteAllBytes(sentinel, sentinelBytes);
        var writes = 0;

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Widget", "Gadget", Ct), apply: true,
            write: (path, bytes) =>
            {
                if (++writes == 2) throw new IOException("disk full");
                TransformRunner.WriteAtomically(path, bytes, overwrite: true);
            });

        Assert.False(report.Applied);
        Assert.Equal(1, report.ExitCode);
        Assert.Contains("disk full", report.Message);
        Assert.Contains("Restored the 1 file(s) already written", report.Message);
        Assert.Equal(originals[0], box.Bytes("App", "A.cs"));
        Assert.Equal(originals[1], box.Bytes("App", "B.cs"));
        Assert.Equal(sentinelBytes, File.ReadAllBytes(sentinel));
    }

    /// <summary>
    /// Narrowing a type a public method returns compiles nowhere but in the gate: no reference
    /// check sees it, so the gate is what refuses it.
    /// </summary>
    [Fact]
    public async Task CompileGate_RefusesAnEditThatBreaksTheBuild_AndLeavesDiskUntouched()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Shop.cs", "namespace App;\npublic class Receipt { }\npublic class Till { public Receipt Ring() => new Receipt(); }\n")]));
        var before = box.Bytes("App", "Shop.cs");

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Receipt", Accessibility.Internal, Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Equal(1, report.ExitCode);
        var error = Assert.Single(report.CompileErrors);
        Assert.Equal("CS0050", error.Id);
        Assert.Equal("App/Shop.cs", error.File);
        Assert.Equal(before, box.Bytes("App", "Shop.cs"));

        var (stdout, stderr) = Render("narrow-visibility", report, OutputFormat.Compact);
        Assert.StartsWith("Refused: 1 file(s) would change but introduce 1 compile error(s); nothing written.", stdout);
        Assert.Contains("App/Shop.cs:3: CS0050", stderr);

        using var json = JsonDocument.Parse(Render("narrow-visibility", report, OutputFormat.Json).Stdout);
        Assert.Equal("CS0050", Assert.Single(json.RootElement.GetProperty("compileErrors").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Refusal_IsReportedOnStderr_WithNonZeroExit()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", RenameSource)]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Nope", "New", Ct), apply: true);

        Assert.Equal(1, report.ExitCode);
        Assert.Equal("Symbol 'Nope' not found.", report.Message);
        var (stdout, stderr) = Render("rename", report, OutputFormat.Compact);
        Assert.Equal("", stdout);
        Assert.Contains("Symbol 'Nope' not found.", stderr);
    }

    // ---------------- rename ----------------

    [Fact]
    public async Task Rename_AcrossProjects_UpdatesTheDeclarationAndEveryReference()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Core", [("Widget.cs", "namespace Core;\npublic class Widget { public static Widget Make() => new Widget(); }\n")]),
            new SandboxProject("App", [("User.cs", "using Core;\nnamespace App;\npublic class User { public Widget W = Widget.Make(); }\n")],
                References: ["Core"]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Widget", "Gadget", Ct), apply: true);

        Assert.True(report.Applied);
        Assert.Empty(report.CompileErrors);
        Assert.Equal("namespace Core;\npublic class Gadget { public static Gadget Make() => new Gadget(); }\n", box.Read("Core", "Widget.cs"));
        Assert.Equal("using Core;\nnamespace App;\npublic class User { public Gadget W = Gadget.Make(); }\n", box.Read("App", "User.cs"));
    }

    [Fact]
    public async Task Rename_InterfaceMember_RenamesTheImplementationAndCallsThroughTheInterface()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", """
            namespace App;
            public interface IGreeter { string Greet(); }
            public class Greeter : IGreeter { public string Greet() => "hi"; }
            public class Caller { public string Run(IGreeter g) => g.Greet(); }
            """)]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "IGreeter.Greet", "Hello", Ct), apply: true);

        Assert.Empty(report.CompileErrors);
        Assert.Equal(N("""
            namespace App;
            public interface IGreeter { string Hello(); }
            public class Greeter : IGreeter { public string Hello() => "hi"; }
            public class Caller { public string Run(IGreeter g) => g.Hello(); }
            """), box.Read("App", "Greeter.cs"));
    }

    [Fact]
    public async Task Rename_UpdatesNameofAndAttributeArguments()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Config.cs", """
            namespace App;
            public class Config
            {
                public const string Key = "k";
                public string Name => nameof(Key);
                [System.ComponentModel.Description(nameof(Key))]
                public void M() { }
            }
            """)]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Config.Key", "Token", Ct), apply: true);

        Assert.Empty(report.CompileErrors);
        var text = box.Read("App", "Config.cs");
        Assert.Contains("public const string Token = \"k\";", text);
        Assert.Contains("public string Name => nameof(Token);", text);
        Assert.Contains("[System.ComponentModel.Description(nameof(Token))]", text);
        Assert.DoesNotContain("Key", text);
    }

    [Fact]
    public async Task Rename_PartialClass_RenamesEveryPart()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("Shape.A.cs", "namespace App;\npublic partial class Shape { public int Sides; }\n"),
            ("Shape.B.cs", "namespace App;\npublic partial class Shape { public Shape Copy() => new Shape(); }\n")
        ]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Shape", "Figure", Ct), apply: true);

        Assert.Empty(report.CompileErrors);
        Assert.Equal(2, report.Edits.Count);
        Assert.Equal("namespace App;\npublic partial class Figure { public int Sides; }\n", box.Read("App", "Shape.A.cs"));
        Assert.Equal("namespace App;\npublic partial class Figure { public Figure Copy() => new Figure(); }\n", box.Read("App", "Shape.B.cs"));
    }

    [Theory]
    [InlineData("1abc", "'1abc' is not a valid C# identifier.")]
    [InlineData("has space", "'has space' is not a valid C# identifier.")]
    [InlineData("class", "'class' is a C# keyword.")]
    public async Task Rename_RejectsANameThatIsNotAnIdentifier(string newName, string message)
    {
        Assert.Equal(message, RenameCommand.InvalidName(newName));
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Greeter.cs", RenameSource)]));

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Greeter.Old", newName, Ct), apply: true);

        Assert.Equal(message, report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public void Rename_AcceptsContextualKeywordsAndUnicodeIdentifiers()
    {
        Assert.Null(RenameCommand.InvalidName("async"));
        Assert.Null(RenameCommand.InvalidName("Größe"));
    }

    // ---------------- narrow-visibility ----------------

    [Fact]
    public async Task Narrow_PartialPublicType_BecomesInternalInEveryPart_KeepingDocsAndAttributes()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
        [
            ("Helper.A.cs", """
                namespace App;
                /// <summary>Helps.</summary>
                [System.Serializable]
                public partial class Helper { }
                """),
            ("Helper.B.cs", """
                namespace App;
                /// <summary>More help.</summary>
                public sealed partial class Helper { public int Count; }
                """),
            ("User.cs", "namespace App;\ninternal class User { Helper H = new Helper(); }\n")
        ]));

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Helper", null, Ct), apply: true);

        Assert.Empty(report.CompileErrors);
        Assert.Equal(N("""
            namespace App;
            /// <summary>Helps.</summary>
            [System.Serializable]
            internal partial class Helper { }
            """), box.Read("App", "Helper.A.cs"));
        Assert.Equal(N("""
            namespace App;
            /// <summary>More help.</summary>
            internal sealed partial class Helper { public int Count; }
            """), box.Read("App", "Helper.B.cs"));
    }

    [Fact]
    public async Task Narrow_MemberUsedOnlyInsideItsType_BecomesPrivate()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Svc.cs", """
            namespace App;
            public class Svc
            {
                public void Run() => Step();
                /// <summary>One step.</summary>
                public void Step() { }
                private class Nested { void M(Svc s) => s.Step(); }
            }
            """)]));

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Svc.Step", null, Ct), apply: true);

        Assert.Empty(report.CompileErrors);
        Assert.Contains("    /// <summary>One step.</summary>\n    private void Step() { }", box.Read("App", "Svc.cs"));
    }

    [Fact]
    public async Task Narrow_ExplicitPrivate_PreservesTheOtherModifiersAndAttributes()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Limits.cs", """
            namespace App;
            public class Limits
            {
                /// <summary>The cap.</summary>
                [System.ComponentModel.Description("cap")]
                public static readonly int Max = 1;
                internal static int Min = 0;
                public int Span() => Max - Min;
            }
            """)]));

        var max = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Limits.Max", Accessibility.Private, Ct), apply: true);
        Assert.Empty(max.CompileErrors);
        box.Reload();
        var min = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Limits.Min", Accessibility.Private, Ct), apply: true);
        Assert.Empty(min.CompileErrors);

        Assert.Equal(N("""
            namespace App;
            public class Limits
            {
                /// <summary>The cap.</summary>
                [System.ComponentModel.Description("cap")]
                private static readonly int Max = 1;
                private static int Min = 0;
                public int Span() => Max - Min;
            }
            """), box.Read("App", "Limits.cs"));
    }

    [Fact]
    public async Task Narrow_MemberUsedElsewhereInItsAssembly_BecomesInternal()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Use.cs", "namespace App;\npublic class A { public static int X; }\npublic class B { int Y => A.X; }\n")]));

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "A.X", null, Ct), apply: false);

        Assert.Empty(report.CompileErrors);
        Assert.Contains("+public class A { internal static int X; }", Assert.Single(report.Edits).Diff);
    }

    [Fact]
    public async Task Narrow_ProtectedInternal_UsedOutsideItsType_BecomesInternal()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Base.cs", "namespace App;\npublic class Base { protected internal void Hook() { } }\npublic class User { void M(Base b) => b.Hook(); }\n")]));

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Base.Hook", null, Ct), apply: false);

        Assert.Contains("+public class Base { internal void Hook() { } }", Assert.Single(report.Edits).Diff);
    }

    [Fact]
    public async Task Narrow_Constructor_IsNamedTypeDotType()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Thing.cs", "namespace App;\npublic class Thing { public Thing() { } }\npublic class Factory { public Thing Make() => new Thing(); }\n")]));

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Thing.Thing", null, Ct), apply: false);

        Assert.Empty(report.CompileErrors);
        Assert.Contains("+public class Thing { internal Thing() { } }", Assert.Single(report.Edits).Diff);
    }

    [Fact]
    public async Task Narrow_UsedFromAnotherAssembly_IsRefusedWithTheLocation()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Lib", [("Api.cs", "namespace Lib;\npublic class Api { public static void Call() { } }\n")]),
            new SandboxProject("App", [("Main.cs", "namespace App;\npublic class Main { void M() => Lib.Api.Call(); }\n")], References: ["Lib"]));

        var auto = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Api.Call", null, Ct), apply: true);
        Assert.Equal(1, auto.ExitCode);
        Assert.Contains("not internal: another assembly uses it at Main.cs:2", auto.Message);

        var explicitInternal = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Lib.Api", Accessibility.Internal, Ct), apply: true);
        Assert.Equal("Cannot make 'Lib.Api' internal: another assembly uses it at Main.cs:2.", explicitInternal.Message);
        Assert.Empty(explicitInternal.Edits);
    }

    [Fact]
    public async Task Narrow_RefusesInterfaceImplementationsOverridesAndSharedDeclarations()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Code.cs", """
            namespace App;
            public interface IRun { void Run(); }
            public class Runner : IRun { public void Run() { } }
            public class Base { public virtual void Go() { } }
            public class Derived : Base { public override void Go() { } }
            public class Pair { public int A, B; protected int P; }
            """)]));

        Assert.Contains("implements App.IRun.Run()",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Runner.Run", null, Ct))).Message);
        Assert.Contains("an override keeps the accessibility",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Derived.Go", null, Ct))).Message);
        Assert.Contains("overridden by App.Derived.Go()",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Base.Go", Accessibility.Internal, Ct))).Message);
        Assert.Contains("declared together with B",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Pair.A", Accessibility.Private, Ct))).Message);
        Assert.Equal("Cannot make 'App.Runner' private: a top-level type cannot be private.",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Runner", Accessibility.Private, Ct))).Message);
        Assert.Equal("'App.Pair.P' is protected; internal is not narrower.",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Pair.P", Accessibility.Internal, Ct))).Message);
    }

    // ---------------- prune-project-ref ----------------

    [Fact]
    public async Task Prune_RemovesOnlyTheUnusedReference_KeepingAttributeTypeArgumentAndBaseTypeUses()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Attr", [("Mark.cs", "namespace Attr;\npublic class MarkAttribute : System.Attribute { }\n")]),
            new SandboxProject("Arg", [("Item.cs", "namespace Arg;\npublic class Item { }\n")]),
            new SandboxProject("Root", [("Base.cs", "namespace Root;\npublic class Base { }\n")]),
            new SandboxProject("Mid", [("Derived.cs", "namespace Mid;\npublic class Derived : Root.Base { }\n")], References: ["Root"]),
            new SandboxProject("Spare", [("Nothing.cs", "namespace Spare;\npublic class Nothing { }\n")]),
            new SandboxProject("Main", [("Main.cs", """
                namespace Main;
                [Attr.Mark]
                public class Holder
                {
                    public System.Collections.Generic.List<Arg.Item> Items = new();
                    public class Sub : Mid.Derived { }
                }
                """)], References: ["Attr", "Arg", "Root", "Mid", "Spare"]));
        var csproj = box.Read("Main", "Main.csproj");

        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, null, Ct), apply: true);

        Assert.True(report.Applied);
        Assert.Empty(report.CompileErrors);
        Assert.Equal("Main/Main.csproj", Assert.Single(report.Edits).File);
        Assert.Equal(csproj.Replace("    <ProjectReference Include=\"..\\Spare\\Spare.csproj\" />\n", ""), box.Read("Main", "Main.csproj"));
    }

    [Fact]
    public async Task Prune_DropsAnItemGroupItEmpties_AndKeepsCrlf()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>

              <ItemGroup>
                <ProjectReference Include="..\Used\Used.csproj" />
              </ItemGroup>

              <ItemGroup>
                <ProjectReference Include="..\Unused\Unused.csproj" />
              </ItemGroup>

            </Project>
            """;
        using var box = await Sandbox.CreateAsync(eol: "\r\n", bom: false,
            new SandboxProject("Used", [("U.cs", "namespace Used;\npublic class U { }\n")]),
            new SandboxProject("Unused", [("N.cs", "namespace Unused;\npublic class N { }\n")]),
            new SandboxProject("Main", [("M.cs", "namespace Main;\npublic class M { public Used.U X = new(); }\n")],
                References: ["Used", "Unused"], Csproj: csproj));

        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, null, Ct), apply: true);

        Assert.True(report.Applied);
        Assert.Equal(N("""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>

              <ItemGroup>
                <ProjectReference Include="..\Used\Used.csproj" />
              </ItemGroup>

            </Project>
            """).Replace("\n", "\r\n"), File.ReadAllText(box.PathOf("Main", "Main.csproj")));
    }

    [Fact]
    public async Task Prune_SkipsApplicationsAndTestProjects_UnlessNamed()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Spare", [("S.cs", "namespace Spare;\npublic class S { }\n")]),
            new SandboxProject("Host", [("Program.cs", "public static class Program { public static void Main() { } }\n")],
                References: ["Spare"], Kind: OutputKind.ConsoleApplication),
            new SandboxProject("Host.Tests", [("T.cs", "namespace Host.Tests;\npublic class T { }\n")], References: ["Spare"]));

        var all = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, null, Ct));
        Assert.Empty(all.Edits);
        Assert.Equal(0, all.ExitCode);

        var host = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, "Host", Ct));
        Assert.Equal("Host/Host.csproj", Assert.Single(host.Edits).File);
        var tests = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, "host.tests", Ct));
        Assert.Equal("Host.Tests/Host.Tests.csproj", Assert.Single(tests.Edits).File);

        var unknown = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, "Nope", Ct));
        Assert.Equal("No project named 'Nope'. Projects: Host, Host.Tests, Spare.", unknown.Message);
    }

    /// <summary>
    /// MSBuild flows Lib's reference to Core into App, and App uses Core through that flow alone.
    /// Lib's code never names Core, but pruning Lib -> Core would break App, so the gate refuses.
    /// </summary>
    [Fact]
    public async Task Prune_RefusesWhenADownstreamProjectReliedOnTheFlowedReference()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Core", [("C.cs", "namespace Core;\npublic class C { }\n")]),
            new SandboxProject("Lib", [("L.cs", "namespace Lib;\npublic class L { }\n")], References: ["Core"]),
            new SandboxProject("App", [("A.cs", "namespace App;\npublic class A { public Lib.L X = new(); public Core.C Y = new(); }\n")],
                References: ["Lib", "Core"], Declares: ["Lib"]));
        var before = box.Read("Lib", "Lib.csproj");

        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, null, Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Equal(1, report.ExitCode);
        Assert.Contains("-    <ProjectReference Include=\"..\\Core\\Core.csproj\" />", Assert.Single(report.Edits).Diff);
        Assert.Contains(report.CompileErrors, e => e.File == "App/A.cs");
        Assert.Equal(before, box.Read("Lib", "Lib.csproj"));
    }

    /// <summary>Views are outside the compilation, so a reference only a view names looks unused to the compiler.</summary>
    [Fact]
    public async Task Prune_KeepsAReferenceOnlyARazorViewNames()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Cards", [("Card.cs", "namespace Cards.Models;\npublic class Card { public string Title = \"\"; }\n")]),
            new SandboxProject("Site", [("Home.cs", "namespace Site;\npublic class Home { }\n")], References: ["Cards"]));
        Assert.Equal("Site/Site.csproj", Assert.Single((await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, null, Ct))).Edits).File);

        File.WriteAllText(box.PathOf("Site", "Index.cshtml"), "@model Cards.Models.Card\n<h1>@Model.Title</h1>\n");
        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, null, Ct));

        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task Narrow_AMemberARazorViewNames_IsNotMadePrivate()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("Site",
            [("Card.cs", "namespace Site;\npublic class Card { public string Title = \"\"; }\n")]));
        File.WriteAllText(box.PathOf("Site", "Index.cshtml"), "@model Site.Card\n<h1>@Model.Title</h1>\n");

        var report = await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Card.Title", null, Ct));

        // Internal stays open: a view compiles into its own project's assembly.
        Assert.Contains("+public class Card { internal string Title = \"\"; }", Assert.Single(report.Edits).Diff);
        Assert.Equal("Cannot make 'Site.Card.Title' private: a Razor view names it, and views are outside the compilation.",
            (await RunAsync(box, s => NarrowVisibilityCommand.PlanAsync(s, "Card.Title", Accessibility.Private, Ct))).Message);
    }

    // ---------------- remove-parameter ----------------

    private const string StoreSource = """
        namespace App;
        public interface IStore { void Save(int id, string note); }
        public class Store : IStore
        {
            /// <summary>Saves.</summary>
            /// <param name="id">The id.</param>
            /// <param name="note">Ignored.</param>
            public void Save(int id, string note) { System.Console.WriteLine(id); }
        }
        public class Client
        {
            public void Use(IStore s, Store c)
            {
                s.Save(1, "a");
                c.Save(note: "b", id: 2);
                s.Save(id: 3, note: "c");
                s.Save(
                    4,
                    "d");
            }
        }
        """;

    [Theory]
    [InlineData("IStore.Save")]
    [InlineData("Store.Save")]
    public async Task RemoveParameter_FromInterfaceAndImplementation_RewritesPositionalAndNamedCalls(string method)
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Store.cs", StoreSource)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, method, "note", Ct), apply: true);

        Assert.True(report.Applied);
        Assert.Empty(report.CompileErrors);
        Assert.Equal(N("""
            namespace App;
            public interface IStore { void Save(int id); }
            public class Store : IStore
            {
                /// <summary>Saves.</summary>
                /// <param name="id">The id.</param>
                public void Save(int id) { System.Console.WriteLine(id); }
            }
            public class Client
            {
                public void Use(IStore s, Store c)
                {
                    s.Save(1);
                    c.Save(id: 2);
                    s.Save(id: 3);
                    s.Save(
                        4);
                }
            }
            """), box.Read("App", "Store.cs"));
    }

    [Fact]
    public async Task RemoveParameter_FromAbstractAndOverride_LeavesCallsThatOmittedTheDefault()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Jobs", [("Job.cs", """
                namespace Jobs;
                public abstract class Job { public abstract void Run(int count, bool verbose = false); }
                public class EchoJob : Job { public override void Run(int count, bool verbose = false) { System.Console.WriteLine(count); } }
                """)]),
            new SandboxProject("App", [("Use.cs", """
                namespace App;
                public class Use
                {
                    public void Go(Jobs.Job j)
                    {
                        j.Run(4);
                        j.Run(5, true);
                        j.Run(verbose: false, count: 6);
                    }
                }
                """)], References: ["Jobs"]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "EchoJob.Run", "verbose", Ct), apply: true);

        Assert.Empty(report.CompileErrors);
        Assert.Equal(N("""
            namespace Jobs;
            public abstract class Job { public abstract void Run(int count); }
            public class EchoJob : Job { public override void Run(int count) { System.Console.WriteLine(count); } }
            """), box.Read("Jobs", "Job.cs"));
        Assert.Contains("j.Run(4);\n        j.Run(5);\n        j.Run(count: 6);", box.Read("App", "Use.cs"));
        Assert.Empty(await box.ReloadErrorsAsync());
    }

    [Fact]
    public async Task RemoveParameter_PicksTheOverloadThatHasTheParameter()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Log.cs", """
            namespace App;
            public class Logger
            {
                public void Log(string message) { }
                public void Log(int code, string unused) { }
                public void Use() { Log("x"); Log(1, "y"); }
            }
            """)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Logger.Log", "unused", Ct));

        Assert.Empty(report.CompileErrors);
        var diff = Assert.Single(report.Edits).Diff;
        Assert.Contains("+    public void Log(int code) { }", diff);
        Assert.Contains("+    public void Use() { Log(\"x\"); Log(1); }", diff);
    }

    [Fact]
    public async Task RemoveParameter_StillUsedInABody_IsRefusedWithTheLine()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Store.cs", StoreSource)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "IStore.Save", "id", Ct), apply: true);

        Assert.Equal("Cannot remove 'id': it is still used at Store.cs:8. Remove those uses first.", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task RemoveParameter_MethodGroupUse_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Store.cs", StoreSource + """

            public class Binder { public System.Action<int, string> Bind(Store s) => s.Save; }
            """)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Store.Save", "note", Ct));

        Assert.Contains("used where its arguments cannot be rewritten (method group or implicit call) at Store.cs:22", report.Message);
    }

    [Fact]
    public async Task RemoveParameter_UnknownParameter_ListsTheMethodsParameters()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Store.cs", StoreSource)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Client.Use", "x", Ct));

        Assert.Equal("'App.Client.Use(App.IStore, App.Store)' has no parameter 'x'. Its parameters: s, c.", report.Message);
    }

    [Fact]
    public async Task RemoveParameter_RefusesAnExtensionMethodsReceiver()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Ext.cs", "namespace App;\npublic static class Ext { public static int Twice(this int x, int unused) => x * 2; }\n")]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Ext.Twice", "x", Ct));

        Assert.StartsWith("'x' is the receiver of extension method", report.Message);
    }

    [Fact]
    public async Task RemoveParameter_ExtensionCalledInReducedForm_DropsTheRightArgument()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App",
            [("Ext.cs", "namespace App;\npublic static class Ext\n{\n    public static int Scale(this int x, int unused, int by) => x * by;\n    public static int Use() => 3.Scale(0, 2) + Scale(4, 0, 5);\n}\n")]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Ext.Scale", "unused", Ct));

        Assert.Empty(report.CompileErrors);
        Assert.Contains("+    public static int Use() => 3.Scale(2) + Scale(4, 5);", Assert.Single(report.Edits).Diff);
    }

    [Fact]
    public async Task RemoveParameter_SideEffectArgument_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Svc.cs", """
            namespace App;
            public class Svc
            {
                private int _n;
                public void Save(int unused) { }
                public void Use() => Save(_n++);
            }
            """)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Svc.Save", "unused", Ct));

        Assert.Contains("side effects", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task Rename_SymbolNamedInRazorView_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("Web", [("Card.cs", "namespace Web;\npublic class Card { public string Title { get; set; } = \"\"; }\n")]));
        File.WriteAllText(Path.Combine(box.Dir, "Web", "Index.cshtml"), "@model Web.Card\n<h1>@Model.Title</h1>\n");

        var report = await RunAsync(box, s => RenameCommand.PlanAsync(s, "Card.Title", "Heading", Ct));

        Assert.Contains("Razor view", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task Prune_TransitiveReferenceNamedInDownstreamRazorView_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Models", [("Card.cs", "namespace Models;\npublic class Card { public string Title => \"\"; }\n")]),
            new SandboxProject("Lib", [("Helper.cs", "namespace Lib;\npublic class Helper { public int One() => 1; }\n")], References: ["Models"]),
            new SandboxProject("Site", [("Program.cs", "namespace Site;\npublic class Startup { public int Run() => new Lib.Helper().One(); }\n")],
                References: ["Lib", "Models"], Declares: ["Lib"]));
        File.WriteAllText(Path.Combine(box.Dir, "Site", "Index.cshtml"), "@model Models.Card\n");

        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, projectName: null, Ct));

        Assert.Contains("Razor view", report.Message);
        Assert.Contains("Site", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task RemoveParameter_OverloadHijack_IsRefused()
    {
        const string code = """
            namespace App;
            public class Service
            {
                public int M(int unused, object value) => 1;
                public int M(string value) => 2;
                public int Call() => M(0, "x");
            }
            """;
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Service.cs", code)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Service.M", "unused", Ct));

        Assert.Contains("silently bind", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task Prune_TransitivePackageReference_IsRefused()
    {
        const string modelsCsproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
              </ItemGroup>
            </Project>
            """;
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Models", [("Card.cs", "namespace Models;\npublic class Card { }\n")], Csproj: modelsCsproj),
            new SandboxProject("Consumer", [("App.cs", "namespace Consumer;\npublic class App { public int One() => 1; }\n")], References: ["Models"]));

        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, projectName: null, Ct));

        Assert.Contains("PackageReference", report.Message);
        Assert.Contains("Newtonsoft.Json", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task Prune_PrivateAssetsAllPackageReference_IsStillAllowed()
    {
        const string modelsCsproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="StyleCop.Analyzers" Version="1.2.0" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """;
        using var box = await Sandbox.CreateAsync(
            new SandboxProject("Models", [("Card.cs", "namespace Models;\npublic class Card { }\n")], Csproj: modelsCsproj),
            new SandboxProject("Consumer", [("App.cs", "namespace Consumer;\npublic class App { public int One() => 1; }\n")], References: ["Models"]));

        var report = await RunAsync(box, s => PruneProjectRefCommand.PlanAsync(s, projectName: null, Ct));

        Assert.Null(report.Message);
        Assert.Single(report.Edits);
    }

    [Fact]
    public async Task RemoveParameter_MethodNamedInRazorView_IsRefused()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("Web",
            [("Card.cs", "namespace Web;\npublic class Card { public string Render(int unused) => \"ok\"; }\n")]));
        File.WriteAllText(Path.Combine(box.Dir, "Web", "Index.cshtml"), "@model Web.Card\n@Model.Render(1)\n");

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Card.Render", "unused", Ct));

        Assert.Contains("Razor view", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task RemoveParameter_InferredTypeArgumentChanges_IsRefused()
    {
        const string code = """
            namespace App;
            public class Service
            {
                public string M<T>(T unused, T value) => typeof(T).Name;
                public string Call(object o) => M(o, "x");
            }
            """;
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Service.cs", code)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Service.M", "unused", Ct));

        Assert.Contains("type argument", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task RemoveParameter_CompetingOverloadCallRedirected_IsRefused()
    {
        const string code = """
            namespace App;
            public class Service
            {
                public int M(int unused, object value) => 1;
                public int M(object value, params int[] rest) => 2;
                public int CallExisting() => M("x");
            }
            """;
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Service.cs", code)]));

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Service.M", "unused", Ct));

        Assert.Contains("competing overload", report.Message);
        Assert.Empty(report.Edits);
    }

    [Fact]
    public async Task RemoveParameter_RefusesUserDefinedConversionOfTupleElement()
    {
        using var box = await Sandbox.CreateAsync(new SandboxProject("App", [("Service.cs", """
            public readonly struct Token
            {
                public static implicit operator int(Token _) { System.Console.WriteLine("converted"); return 0; }
            }
            public class Service
            {
                public static void Handle((int, int) unused) { }
                public static void Call((Token, int) value) => Handle(value);
            }
            """)]));
        var before = box.Bytes("App", "Service.cs");

        var report = await RunAsync(box, s => RemoveParameterCommand.PlanAsync(s, "Service.Handle", "unused", Ct), apply: true);

        Assert.False(report.Applied);
        Assert.Contains("side effects", report.Message);
        Assert.Equal(before, box.Bytes("App", "Service.cs"));
    }

    // ---------------- Helpers ----------------

    private static async Task<TransformReport> RunAsync(Sandbox box, Func<Solution, Task<TransformResult>> plan,
        bool apply = false, Action<string, byte[]>? write = null) =>
        await TransformRunner.ExecuteAsync(box.Solution, await plan(box.Solution), apply, Ct, write);

    /// <summary>A raw string literal's text with LF line breaks, whatever the checkout's line endings.</summary>
    private static string N(string text) => text.Replace("\r\n", "\n");

    private static (string Stdout, string Stderr) Render(string command, TransformReport report, OutputFormat format)
    {
        var stdout = new StringWriter { NewLine = "\n" };
        var stderr = new StringWriter { NewLine = "\n" };
        TransformRunner.Write(command, report, apply: false, format, stdout, stderr);
        return (stdout.ToString(), stderr.ToString());
    }
}

/// <param name="References">What the workspace hands the compilation, as MSBuild would after flowing transitive references.</param>
/// <param name="Declares">What the csproj declares; <paramref name="References"/> when null.</param>
/// <param name="Csproj">The csproj text verbatim, instead of one generated from <paramref name="Declares"/>.</param>
internal sealed record SandboxProject(string Name, (string File, string Source)[] Files, string[]? References = null,
    string[]? Declares = null, OutputKind Kind = OutputKind.DynamicallyLinkedLibrary, string? Csproj = null);

/// <summary>
/// An ad-hoc solution whose files are written to a temp directory and loaded back from it, so a
/// transform's writes can be read off disk. <c>Dir/Name/Name.csproj</c> and <c>Dir/Name/File</c>.
/// </summary>
internal sealed class Sandbox : IDisposable
{
    private static readonly Lazy<MetadataReference[]> RuntimeReferences = new(() =>
        (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray());

    private readonly SandboxProject[] _projects;
    private AdhocWorkspace _workspace = new();

    public string Dir { get; }
    public Solution Solution { get; private set; } = null!;

    private Sandbox(string dir, SandboxProject[] projects)
    {
        Dir = dir;
        _projects = projects;
    }

    public static Task<Sandbox> CreateAsync(params SandboxProject[] projects) => CreateAsync("\n", false, projects);

    public static async Task<Sandbox> CreateAsync(string eol, bool bom, params SandboxProject[] projects)
    {
        var box = new Sandbox(Directory.CreateTempSubdirectory("reforge-transform-").FullName, projects);
        var encoding = new UTF8Encoding(bom);
        foreach (var p in projects)
        {
            Directory.CreateDirectory(Path.Combine(box.Dir, p.Name));
            var csproj = p.Csproj ?? string.Join("\n", new[] { "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>" }
                .Concat((p.Declares ?? p.References ?? []).Select(d => $"    <ProjectReference Include=\"..\\{d}\\{d}.csproj\" />"))
                .Concat(["  </ItemGroup>", "</Project>", ""]));
            File.WriteAllText(box.PathOf(p.Name, p.Name + ".csproj"), csproj.Replace("\r\n", "\n").Replace("\n", eol), encoding);
            foreach (var (file, source) in p.Files)
                File.WriteAllText(box.PathOf(p.Name, file), source.Replace("\r\n", "\n").Replace("\n", eol), encoding);
        }
        box.Reload();

        // A test whose starting point does not compile would prove nothing about the gate.
        foreach (var project in box.Solution.Projects)
        {
            var errors = (await project.GetCompilationAsync())!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(errors.Count == 0, $"{project.Name} does not compile: {string.Join("; ", errors.Take(3))}");
        }
        return box;
    }

    public string PathOf(string project, string file) => Path.Combine(Dir, project, file);
    public byte[] Bytes(string project, string file) => File.ReadAllBytes(PathOf(project, file));
    public string Read(string project, string file) => File.ReadAllText(PathOf(project, file)).Replace("\r\n", "\n");

    /// <summary>Loads the solution again from the files as they are now on disk.</summary>
    public void Reload()
    {
        _workspace.Dispose();
        _workspace = new AdhocWorkspace();
        var ids = _projects.ToDictionary(p => p.Name, p => ProjectId.CreateNewId(p.Name), StringComparer.Ordinal);
        var infos = _projects.Select(p => ProjectInfo.Create(ids[p.Name], VersionStamp.Create(), p.Name, p.Name, LanguageNames.CSharp,
            filePath: PathOf(p.Name, p.Name + ".csproj"),
            compilationOptions: new CSharpCompilationOptions(p.Kind),
            documents: p.Files.Select(f =>
            {
                var path = PathOf(p.Name, f.File);
                using var stream = File.OpenRead(path);
                var text = SourceText.From(stream);
                return DocumentInfo.Create(DocumentId.CreateNewId(ids[p.Name]), f.File, filePath: path,
                    loader: TextLoader.From(TextAndVersion.Create(text, VersionStamp.Create(), path)));
            }),
            projectReferences: (p.References ?? []).Select(r => new ProjectReference(ids[r])),
            metadataReferences: RuntimeReferences.Value)).ToList();
        Solution = _workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            filePath: Path.Combine(Dir, "Sandbox.slnx"), projects: infos));
    }

    /// <summary>The compile errors of the solution loaded fresh from disk.</summary>
    public async Task<List<Diagnostic>> ReloadErrorsAsync()
    {
        Reload();
        var errors = new List<Diagnostic>();
        foreach (var project in Solution.Projects)
            errors.AddRange((await project.GetCompilationAsync())!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return errors;
    }

    public void Dispose()
    {
        _workspace.Dispose();
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
    }
}

/// <summary>
/// Dry runs against the MSBuild-loaded sample solution: the transforms see what a real workspace
/// hands them, and nothing on disk may change.
/// </summary>
[Collection("SampleSolution")]
public class TransformSampleSolutionTests(SampleSolutionFixture fixture)
{
    [Fact]
    public async Task Rename_InterfaceMember_ReachesImplementationsAndCallersAcrossProjects_WithoutWriting()
    {
        var plan = await RenameCommand.PlanAsync(fixture.Solution, "IUserService.GetAllUsersAsync", "ListUsersAsync", CancellationToken.None);
        var files = EditedFiles(plan);

        var report = await TransformRunner.ExecuteAsync(fixture.Solution, plan, apply: false, CancellationToken.None);

        Assert.Empty(report.CompileErrors);
        Assert.False(report.Applied);
        var edited = report.Edits.Select(e => e.File).ToList();
        Assert.Contains(edited, f => f.EndsWith("SampleSolution.Core/Interfaces/IUserService.cs", StringComparison.Ordinal));
        Assert.Contains(edited, f => f.EndsWith("SampleSolution.Services/UserService.cs", StringComparison.Ordinal));
        Assert.Contains(edited, f => f.EndsWith("SampleSolution.Services/CachedUserService.cs", StringComparison.Ordinal));
        foreach (var (path, text) in files)
            Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public async Task Rename_Type_RewritesItsNameofUse()
    {
        var plan = await RenameCommand.PlanAsync(fixture.Solution, "SampleSolution.Services.UserService", "UserManager", CancellationToken.None);

        var report = await TransformRunner.ExecuteAsync(fixture.Solution, plan, apply: false, CancellationToken.None);

        Assert.Empty(report.CompileErrors);
        var controller = Assert.Single(report.Edits, e => e.File.EndsWith("Controllers/UserController.cs", StringComparison.Ordinal));
        Assert.Contains("+        return nameof(Services.UserManager);", controller.Diff);
    }

    /// <summary>The files the plan would change, with their text on disk now.</summary>
    private static List<(string Path, string Text)> EditedFiles(TransformResult plan)
    {
        var after = Assert.IsType<TransformPlan>(plan).After;
        return after.GetChanges(after.Workspace.CurrentSolution).GetProjectChanges()
            .SelectMany(change => change.GetChangedDocuments().Select(id => change.OldProject.GetDocument(id)?.FilePath))
            .OfType<string>()
            .Select(path => (path, File.ReadAllText(path)))
            .ToList();
    }
}
