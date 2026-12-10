namespace Reforge.Tests;

/// <summary>
/// <c>projectReference</c> prices the sections a project's code names, on any path; what the
/// compiler reaches only through a used project's own use is reported and free. Satellites
/// (<c>foldableSatellite</c>) and two-way section dependencies (<c>mutualSectionDependency</c>)
/// are priced so that neither a fold nor its evasions are mispriced.
/// </summary>
public class NamedReachTests
{
    private const string C = "namespace Fx.C; public class Engine { public int Run() => 1; }";
    private const string B = "namespace Fx.B; public class Mailer { public int Send() => new Fx.C.Engine().Run(); }";
    private const string AUsesB = "namespace Fx.A; public class Use { public int Go() => new Fx.B.Mailer().Send(); }";

    [Fact]
    public async Task ACodeUsingOnlyB_IsChargedForB_AndReachesCOnlyThroughTheClosure()
    {
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.C", C, []),
            new AdhocProject("Fx.B", B, ["Fx.C"]),
            new AdhocProject("Fx.A", AUsesB, ["Fx.B", "Fx.C"], Declares: ["Fx.B"]));

        var charged = report.Entries("projectReference").Where(e => e.Group == "A").ToList();
        Assert.Equal(["B"], charged.Select(e => e.Symbol));
        var reach = Assert.Single(report.ProjectReach, r => r.Project == "Fx.A");
        Assert.Equal(["B"], reach.Named);
        Assert.Empty(reach.Undeclared);
        Assert.Equal(["C"], reach.ClosureOnly);
    }

    [Fact]
    public async Task NamingCWithoutAReference_ChargesCOnce_AndReportsItUndeclared()
    {
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.C", C, []),
            new AdhocProject("Fx.B", B, ["Fx.C"]),
            new AdhocProject("Fx.A", "namespace Fx.A; public class Use { public int Go() => new Fx.B.Mailer().Send() + new Fx.C.Engine().Run(); }",
                ["Fx.B", "Fx.C"], Declares: ["Fx.B"]));

        var charged = report.Entries("projectReference").Where(e => e.Group == "A").OrderBy(e => e.Symbol, StringComparer.Ordinal).ToList();
        Assert.Equal(["B", "C"], charged.Select(e => e.Symbol));
        Assert.All(charged, e => Assert.Equal(5, e.Points));
        Assert.Equal("Fx.A -> C (undeclared)", charged[1].Detail);
        Assert.Equal(["C"], Assert.Single(report.ProjectReach, r => r.Project == "Fx.A").Undeclared);
        Assert.Contains(report.Diagnostics, d => d.Code == "undeclaredProjectReference" && d.Message.Contains("Fx.A -> C"));
    }

    [Fact]
    public async Task ClosureOnlyReach_DownAChain_CostsNothing()
    {
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.D", "namespace Fx.D; public class Root { public int Value => 2; }", []),
            new AdhocProject("Fx.C", "namespace Fx.C; public class Engine { public int Run() => new Fx.D.Root().Value; }", ["Fx.D"]),
            new AdhocProject("Fx.B", B, ["Fx.C", "Fx.D"]),
            new AdhocProject("Fx.A", AUsesB, ["Fx.B", "Fx.C", "Fx.D"], Declares: ["Fx.B"]));

        Assert.Equal(["B"], report.Entries("projectReference").Where(e => e.Group == "A").Select(e => e.Symbol));
        Assert.Equal(["C", "D"], Assert.Single(report.ProjectReach, r => r.Project == "Fx.A").ClosureOnly);
    }

    // ---------------- Satellites ----------------

    // The satellite declares its interface in its home's namespace, so folding it moves no line of code.
    private const string Letters = "namespace Fx.Mail { public interface IMailer { void Send(string to); } }";
    private const string Mailer = "namespace Fx.Mail { internal sealed class Mailer : IMailer { public void Send(string to) { } } }";
    private const string Shop = """
        namespace Fx.Shop
        {
            public class Checkout
            {
                private readonly Fx.Mail.IMailer _mailer;
                public Checkout(Fx.Mail.IMailer mailer) => _mailer = mailer;
                public void Done() => _mailer.Send("x");
            }
        }
        """;
    private const string Receipts = "namespace Fx.Mail { public static class Receipts { public static string Of(Fx.Shop.Checkout c) => c.ToString() ?? \"\"; } }";
    private const string Clock = "namespace Fx.Base { public interface IClock { System.DateTime Now { get; } } public sealed class Clock : IClock { public System.DateTime Now => System.DateTime.UtcNow; } }";
    private const string ShopWithClock = """
        namespace Fx.Shop
        {
            public class Checkout
            {
                private readonly Fx.Mail.IMailer _mailer;
                private readonly Fx.Base.IClock _clock;
                public Checkout(Fx.Mail.IMailer mailer, Fx.Base.IClock clock) { _mailer = mailer; _clock = clock; }
                public void Done() => _mailer.Send(_clock.Now.ToString());
            }
        }
        """;

    private static Task<ScoreReport> WithSatellite() => AdhocProjects.ScoreAsync(
        new AdhocProject("Fx.Letters", Letters, []),
        new AdhocProject("Fx.Mail", Mailer, ["Fx.Letters"]),
        new AdhocProject("Fx.Shop", Shop, ["Fx.Letters"]));

    [Fact]
    public async Task ASatellite_FoldsIntoItsHomeSection_AndIsChargedToIt()
    {
        var report = await WithSatellite();

        Assert.Equal("Mail", report.SectionByAssembly["Fx.Letters"]);
        var satellite = Assert.Single(report.Satellites);
        Assert.Equal(("Fx.Letters", "Fx.Mail", true), (satellite.Satellite, satellite.Home, satellite.Foldable));
        var entry = Assert.Single(report.Entries("foldableSatellite"));
        Assert.Equal(("Mail", "Fx.Letters", 25), (entry.Group, entry.Symbol, entry.Points));
        Assert.Contains("Fx.Mail", entry.Detail);
    }

    [Fact]
    public async Task FoldingASatellite_ChangesNoProjectReference_AndSavesTheCharge()
    {
        var before = await WithSatellite();
        var after = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Mail", Letters + "\n" + Mailer, []),
            new AdhocProject("Fx.Shop", Shop, ["Fx.Mail"]));

        // Checkout holds IMailer, a write interface of Mail's, so the edge is priced there and the
        // reference floor is waived, with the satellite and without it.
        Assert.Equal(Charged(before), Charged(after));
        Assert.Equal(["Shop: Checkout"], Charged(after));
        Assert.Equal(0, before.Points("projectReference"));
        Assert.Equal(0, after.Points("projectReference"));
        Assert.Equal(25, before.Points("foldableSatellite"));
        Assert.Equal(0, after.Points("foldableSatellite"));
        Assert.Equal(-25, after.Total - before.Total);

        static List<string> Charged(ScoreReport r) => r.Entries("crossSectionFullService").Select(e => $"{e.Group}: {e.Symbol}").Order().ToList();
    }

    [Fact]
    public async Task ASatelliteAndItsHomeNamingOneSection_PayForItOnce_SoTheFoldChangesNothing()
    {
        const string LettersWithClock = "namespace Fx.Mail { public interface IMailer { void Send(string to); System.DateTime At(Fx.Base.IClock clock); } }";
        const string MailerWithClock = "namespace Fx.Mail { internal sealed class Mailer : IMailer { public void Send(string to) { } public System.DateTime At(Fx.Base.IClock clock) => clock.Now; } }";
        var before = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Base", Clock, []),
            new AdhocProject("Fx.Letters", LettersWithClock, ["Fx.Base"]),
            new AdhocProject("Fx.Mail", MailerWithClock, ["Fx.Letters", "Fx.Base"]));
        var after = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Base", Clock, []),
            new AdhocProject("Fx.Mail", LettersWithClock + "\n" + MailerWithClock, ["Fx.Base"]));

        // Mailer takes Base's IClock, a read interface: charged once to Mail, whichever of its assemblies names it.
        Assert.Equal(["Mail: Mailer"], before.Entries("crossSectionReadInterface").Select(e => $"{e.Group}: {e.Symbol}"));
        Assert.Equal(before.Points("crossSectionReadInterface"), after.Points("crossSectionReadInterface"));
        Assert.Equal(0, before.Points("projectReference"));
        Assert.Equal(0, after.Points("projectReference"));
    }

    [Fact]
    public async Task ACycleBreakingSatellite_IsFree_AndAFakeBackEdgeDoesNotLowerTheScore()
    {
        var foldable = await WithSatellite();
        // Mail now names Shop, so merging Letters into Mail would make Mail and Shop reference each other.
        var cycle = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Letters", Letters, []),
            new AdhocProject("Fx.Mail", Mailer + "\n" + Receipts, ["Fx.Letters", "Fx.Shop"]),
            new AdhocProject("Fx.Shop", Shop, ["Fx.Letters"]));

        Assert.Equal(0, cycle.Points("foldableSatellite"));
        Assert.Equal("Fx.Shop", Assert.Single(cycle.Satellites).CycleVia);
        Assert.Contains(cycle.Diagnostics, d => d.Code == "satelliteBreaksCycle" && d.Message.Contains("cycle via Fx.Shop"));
        Assert.Equal(20, cycle.Points("mutualSectionDependency"));
        Assert.Equal([10, 10], cycle.Entries("mutualSectionDependency").Select(e => e.Points));
        Assert.True(cycle.Total >= foldable.Total, $"escaping the fold through a back edge scored {cycle.Total} < {foldable.Total}");
    }

    [Fact]
    public async Task DumpingASatelliteIntoASharedAssembly_DoesNotBeatTheFold()
    {
        var fold = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Base", Clock, []),
            new AdhocProject("Fx.Mail", Letters + "\n" + Mailer, []),
            new AdhocProject("Fx.Shop", ShopWithClock, ["Fx.Mail", "Fx.Base"]));
        var dump = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Base", Clock + "\n" + Letters, []),
            new AdhocProject("Fx.Mail", Mailer, ["Fx.Base"]),
            new AdhocProject("Fx.Shop", ShopWithClock, ["Fx.Base"]));

        Assert.Empty(dump.Satellites);
        // IMailer still belongs to Mail, its only implementation, wherever it is declared.
        Assert.Equal(fold.Points("crossSectionFullService"), dump.Points("crossSectionFullService"));
        Assert.Contains(dump.Entries("crossSectionFullService"), e => e.Group == "Shop" && e.Symbol == "Checkout" && e.Detail!.Contains("IMailer"));
        Assert.True(dump.Total >= fold.Total, $"dumping into Base scored {dump.Total} < folding {fold.Total}");
    }

    [Fact]
    public async Task AnExtensionPointItsOwnSectionDeclares_IsNotAReferenceToItsImplementer()
    {
        // Mail consumes IMailer; only Shop implements it. Mail naming its own interface reaches nothing.
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Mail", Letters + "\nnamespace Fx.Mail { public class Outbox { public void Flush(IMailer m) => m.Send(\"x\"); } }", []),
            new AdhocProject("Fx.Shop", "namespace Fx.Shop { internal sealed class ShopMailer : Fx.Mail.IMailer { public void Send(string to) { } } }", ["Fx.Mail"]));

        Assert.DoesNotContain(report.Entries("projectReference"), e => e.Group == "Mail");
        Assert.Empty(Assert.Single(report.ProjectReach, r => r.Project == "Fx.Mail").Named);
    }

    [Fact]
    public async Task ASectionThatImplementsItsOwnInterfaces_IsNeverASatellite()
    {
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.Hub", "namespace Fx.Hub { public interface IHub { } internal sealed class Hub : IHub { } public interface IPlugin { } }", []),
            new AdhocProject("Fx.Letters", Letters, []),
            new AdhocProject("Fx.Mail", Mailer + "\nnamespace Fx.Mail { internal sealed class Plugin : Fx.Hub.IPlugin { } }", ["Fx.Letters", "Fx.Hub"]),
            new AdhocProject("Fx.Shop", Shop, ["Fx.Letters"]));

        Assert.Equal(["Fx.Letters"], report.Satellites.Select(s => s.Satellite));
        Assert.Equal("Hub", report.SectionByAssembly["Fx.Hub"]);
    }

    // ---------------- Baseline version ----------------

    [Fact]
    public void ABaselineFromAnotherScoringVersion_IsNotCompared()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "total": 10, "surfaceTotal": 10, "implementationShapeTotal": 0 }""");
            Assert.Contains("rescore the baseline commit", SurfaceScoreBaseline.VersionMismatch(path));
            File.WriteAllText(path, $$"""{ "scoringVersion": {{SurfaceScoreBaseline.ScoringVersion - 1}}, "total": 10 }""");
            Assert.Contains("rescore the baseline commit", SurfaceScoreBaseline.VersionMismatch(path));
            File.WriteAllText(path, $$"""{ "scoringVersion": {{SurfaceScoreBaseline.ScoringVersion}}, "total": 10 }""");
            Assert.Null(SurfaceScoreBaseline.VersionMismatch(path));
        }
        finally { File.Delete(path); }
    }
}
