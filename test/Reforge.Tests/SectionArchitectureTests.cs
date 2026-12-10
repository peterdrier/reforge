using Microsoft.CodeAnalysis;

namespace Reforge.Tests;

/// <summary>
/// Section architecture through SurfaceScoreEngine against the sample solution: the
/// write-capable-use rule, the escape advisory, conservationAnchors, and the conservation gate.
/// Sections are the sample's assemblies (Camp + Camp.Contracts, Lodge, Dorm, Tent, Reporting) -
/// no config maps types into them.
/// </summary>
[Collection("SampleSolution")]
public class SectionArchitectureTests
{
    private readonly SampleSolutionFixture _fixture;
    public SectionArchitectureTests(SampleSolutionFixture fixture) => _fixture = fixture;

    private string Dir => LocationHelper.GetSolutionDirectory(_fixture.Solution);

    private async Task<ScoreReport> Score(SurfaceScoreConfig? cfg = null)
    {
        var engine = new SurfaceScoreEngine(cfg ?? SurfaceScoreConfig.Default(), Dir);
        return await engine.ScoreAsync(_fixture.Solution, CancellationToken.None);
    }

    // ---------------- Cross-section read-only use of a write-capable interface ----------------

    [Fact]
    public async Task WriteCapableUsedReadOnly_ChargesTheCrossSectionReadOnlyConsumer()
    {
        var report = await Score();

        // CampReportBuilder injects the Camp full interface from another section and only reads.
        // One rule prices that, whichever side of a section boundary the dependency comes from;
        // the boundary itself is priced by crossSectionFullService.
        var reporting = report.Groups["Reporting"];
        Assert.Contains(reporting.Entries, e => e.Rule == "writeCapableInterfaceUsedReadOnly" && e.Symbol == "CampReportBuilder");
    }

    [Fact]
    public async Task WriteSurfaceUnverified_WhenDependencyEscapes_IsAdvisoryOnly()
    {
        var report = await Score();

        // CampDelegator passes the dep onward, so its calls are not provably read-only: no charge,
        // an advisory diagnostic instead.
        var reporting = report.Groups["Reporting"];
        Assert.DoesNotContain(reporting.Entries, e => e.Rule == "writeCapableInterfaceUsedReadOnly" && e.Symbol == "CampDelegator");
        Assert.Contains(report.Diagnostics, d => d.Code == "writeSurfaceUseUnverified" && d.Message.Contains("CampDelegator"));
    }

    // ---------------- Satellites: contracts, not layers ----------------

    [Fact]
    public async Task SampleContracts_StillFoldIntoCamp()
    {
        var report = await Score();

        Assert.Contains(report.Satellites, s => (s.Satellite, s.Home) == ("SampleSolution.Camp.Contracts", "SampleSolution.Camp"));
        Assert.Equal("Camp", report.SectionByAssembly["SampleSolution.Camp.Contracts"]);
    }

    private const string CaDomain = """
        namespace Ca.Domain
        {
            public class Order
            {
                public int Id { get; set; }
                public bool Shipped { get; private set; }
                public void Ship() { if (!Shipped) Shipped = true; }
            }
            public interface IOrderRepository { Order Find(int id); void Add(Order order); }
        }
        """;
    private const string CaApplication = """
        namespace Ca.Application
        {
            public interface IAppDbContext { int SaveChanges(); }
            public sealed record ShipOrder(int Id);
            public class ShipOrderHandler
            {
                private readonly Ca.Domain.IOrderRepository _orders;
                private readonly IAppDbContext _db;
                public ShipOrderHandler(Ca.Domain.IOrderRepository orders, IAppDbContext db) { _orders = orders; _db = db; }
                public int Handle(ShipOrder command) { _orders.Find(command.Id).Ship(); return _db.SaveChanges(); }
            }
        }
        """;
    private const string CaInfrastructure = """
        namespace Ca.Infrastructure
        {
            internal sealed class OrderRepository : Ca.Domain.IOrderRepository
            {
                public Ca.Domain.Order Find(int id) => new Ca.Domain.Order { Id = id };
                public void Add(Ca.Domain.Order order) { }
            }
            internal sealed class AppDbContext : Ca.Application.IAppDbContext { public int SaveChanges() => 1; }
        }
        """;

    [Fact]
    public async Task CleanArchitecture_CoreLayersAreNotFoldedIntoInfrastructure()
    {
        // Infrastructure implements every port Domain and Application declare: the satellite shape.
        // Both layers also hold an entity or a handler, so neither is a contracts assembly.
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Ca.Domain", CaDomain, []),
            new AdhocProject("Ca.Application", CaApplication, ["Ca.Domain"]),
            new AdhocProject("Ca.Infrastructure", CaInfrastructure, ["Ca.Domain", "Ca.Application"]));

        Assert.Empty(report.Satellites);
        Assert.Equal(0, report.Points("foldableSatellite"));
        Assert.Equal("Domain", report.SectionByAssembly["Ca.Domain"]);
        Assert.Equal("Application", report.SectionByAssembly["Ca.Application"]);
    }

    private const string BillingContracts = """
        namespace Vs.Billing
        {
            public interface IInvoiceService { InvoiceDto Get(int id); }
            public sealed record InvoiceDto(int Id, decimal Amount, InvoiceStatus Status)
            {
                public InvoiceDto Discounted(decimal rate) => this with { Amount = Amount * (1 - rate) };
            }
            public enum InvoiceStatus { Draft, Issued }
            public class InvoiceFilter { public int? Year { get; set; } public bool HasYear => Year is not null; }
            public readonly struct Money { public decimal Value { get; } public Money(decimal v) => Value = v; public Money Plus(Money m) => new(Value + m.Value); }
            public static class BillingPolicies { public const string Admin = "BillingAdmin"; public static decimal Vat(decimal a) => a * 0.21m; }
            public sealed class InvoiceNotFoundException : System.Exception { public InvoiceNotFoundException(int id) : base($"invoice {id}") { } }
            public delegate void InvoiceIssued(int id);
            [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class BillingAuditAttribute : System.Attribute { }
        }
        """;
    private const string Billing = """
        namespace Vs.Billing
        {
            internal sealed class InvoiceService : IInvoiceService
            {
                public InvoiceDto Get(int id) => new(id, BillingPolicies.Vat(100), InvoiceStatus.Issued);
            }
        }
        """;
    private const string BillingConsumer = """
        namespace Vs.Web
        {
            public class InvoicePage
            {
                private readonly Vs.Billing.IInvoiceService _invoices;
                public InvoicePage(Vs.Billing.IInvoiceService invoices) => _invoices = invoices;
                public decimal Show(int id) => _invoices.Get(id).Amount;
            }
        }
        """;

    [Fact]
    public async Task VerticalSliceContracts_StillFoldIntoTheirSection()
    {
        // Interfaces, a record with a method, an enum, a DTO class, a struct, a static helper, an
        // exception, a delegate and an attribute: all contracts, none a behaviour-bearing class.
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Vs.Billing.Contracts", BillingContracts, []),
            new AdhocProject("Vs.Billing", Billing, ["Vs.Billing.Contracts"]),
            new AdhocProject("Vs.Web", BillingConsumer, ["Vs.Billing.Contracts"]));

        var satellite = Assert.Single(report.Satellites);
        Assert.Equal(("Vs.Billing.Contracts", "Vs.Billing"), (satellite.Satellite, satellite.Home));
        Assert.Equal("Billing", report.SectionByAssembly["Vs.Billing.Contracts"]);
    }

    [Fact]
    public async Task OneBehaviourBearingClass_MakesAnAssemblyAnythingButContracts()
    {
        const string Calculator = "namespace Vs.Billing { public class InvoiceCalculator { public decimal Total(InvoiceDto i) => i.Amount * 2; } }";
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Vs.Billing.Contracts", BillingContracts + "\n" + Calculator, []),
            new AdhocProject("Vs.Billing", Billing, ["Vs.Billing.Contracts"]),
            new AdhocProject("Vs.Web", BillingConsumer, ["Vs.Billing.Contracts"]));

        Assert.Empty(report.Satellites);
    }

    private const string MxMarkers = """
        namespace Mx
        {
            public interface IRequest<out TResponse> { }
            public interface INotification { }
        }
        """;
    private const string MxLibrary = """
        namespace Mx
        {
            public static class Mediator
            {
                public static string Send<T>(IRequest<T> request) => request.ToString() ?? "";
                public static void Publish(INotification notification) { }
            }
        }
        """;
    private const string MxExamples = """
        namespace Mx.Examples
        {
            public sealed class Ping : Mx.IRequest<string> { }
            public sealed class Jing : Mx.IRequest<int> { }
            public sealed class Pinged : Mx.INotification { }
            public sealed class Ponged : Mx.INotification { }
            public static class Runner { public static string Run() => Mx.Mediator.Send(new Ping()); }
        }
        """;

    [Fact]
    public async Task MarkerContracts_TaggedOnlyBySamples_AreNotTheSamplesSatellite()
    {
        // A sample tags its requests with the library's markers. There is nothing to implement, so
        // that is no evidence the contracts belong to the sample.
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Mx.Contracts", MxMarkers, []),
            new AdhocProject("Mx", MxLibrary, ["Mx.Contracts"]),
            new AdhocProject("Mx.Examples", MxExamples, ["Mx.Contracts", "Mx"]));

        Assert.Empty(report.Satellites);
        Assert.Equal("Contracts", report.SectionByAssembly["Mx.Contracts"]);
    }

    [Fact]
    public async Task ContractsImplementedByTheLibrary_FoldIntoIt_NotIntoTheSampleTaggingItsMarkers()
    {
        const string Publisher = "namespace Mx { public interface IPublisher { void Publish(INotification n); } }";
        const string LibraryPublisher = "namespace Mx { internal sealed class Publisher : IPublisher { public void Publish(INotification n) { } } }";
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Mx.Contracts", MxMarkers + "\n" + Publisher, []),
            new AdhocProject("Mx", MxLibrary + "\n" + LibraryPublisher, ["Mx.Contracts"]),
            new AdhocProject("Mx.Examples", MxExamples, ["Mx.Contracts", "Mx"]));

        var satellite = Assert.Single(report.Satellites);
        Assert.Equal(("Mx.Contracts", "Mx"), (satellite.Satellite, satellite.Home));
    }

    // ---------------- conservationAnchors emission ----------------

    [Fact]
    public async Task ConservationAnchors_EmittedFqKeyedWithRecursivePaths()
    {
        var report = await Score();

        var primary = report.ConservationAnchors.Single(a => a.Key.EndsWith("CampInfo") && a.Role == "primaryInfoDto");
        Assert.Equal("Camp", primary.Section);
        Assert.Contains("CampInfo.Seasons[].Members[].UserId", primary.Paths);
        // interface anchor carries {name, returns}
        var read = report.ConservationAnchors.Single(a => a.Key.EndsWith("ICampServiceRead") && a.Role == "readServiceInterface");
        Assert.Contains(read.Methods, m => m.Name == "GetByIdAsync");
        // per-anchor byRule points exist for the read interface
        Assert.True(read.ByRule.ContainsKey("exportedReadMethod"));
    }

    [Fact]
    public async Task ConservationAnchors_AreReportLevel_IndependentOfTopCap()
    {
        // The engine emits conservationAnchors at the report level; no command --top/--top-symbols
        // cap can suppress them. Assert the list is populated straight off the engine.
        var report = await Score();

        Assert.NotEmpty(report.ConservationAnchors);
        Assert.Contains(report.ConservationAnchors, a => a.Role == "readServiceInterface");
        Assert.Contains(report.ConservationAnchors, a => a.Role == "primaryInfoDto");
    }

    // ---------------- Plan C: conservation gate end-to-end through real anchors ----------------

    [Fact]
    public async Task ConservationGate_EndToEnd_ExistingFactConsolidation()
    {
        var now = await Score();

        // Baseline = the current real anchors + an EXTRA removed read method "GetMembersAsync"
        // whose fact "Members" is already on CampInfo.Seasons[].Members[...] in both the baseline
        // and current inventories -> existingDtoFact -> canonical-consolidation.
        var path = Path.GetTempFileName();
        File.WriteAllText(path, BuildBaselineJson(now, "Camp", ("GetMembersAsync", "List<CampMemberInfo>")));
        try
        {
            var cmp = SurfaceScoreBaseline.Compare(now, path);
            var v = cmp.ConservationVerdicts.Single(x => x.Section == "Camp");
            Assert.Equal("canonical-consolidation", v.Kind);
            Assert.True(v.Improvement);
            Assert.Contains(v.Methods, m => m.RemovedMethod == "GetMembersAsync" && m.CoverageKind == "existingDtoFact");
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Serializes a real report into a baseline JSON, appending one extra "removed" read method to
    /// the section's read-interface anchor (and bumping its read-surface points) so the gate sees a drop.
    /// </summary>
    private static string BuildBaselineJson(ScoreReport now, string section, (string name, string returns) extraMethod)
    {
        var anchors = now.ConservationAnchors.Select(a =>
        {
            var methods = a.Methods.Select(m => new { name = m.Name, returns = m.Returns }).ToList();
            if (a.Section == section && a.Role == "readServiceInterface")
                methods.Add(new { name = extraMethod.name, returns = extraMethod.returns });
            return new { key = a.Key, section = a.Section, role = a.Role, paths = a.Paths, methods };
        }).ToArray();

        var baseline = new
        {
            total = now.Total,
            surfaceTotal = now.SurfaceTotal,
            implementationShapeTotal = now.ImplementationShapeTotal,
            byRule = now.ByRule,
            groups = now.Groups.Values.Select(g => new
            {
                name = g.Name,
                total = g.Total,
                surfaceTotal = g.Name == section ? g.SurfaceTotal + 6 : g.SurfaceTotal,
                implementationShapeTotal = g.ImplementationShapeTotal,
                byRule = g.Name == section
                    ? g.ByRule.ToDictionary(kv => kv.Key, kv => kv.Key == "exportedReadMethod" ? kv.Value + 6 : kv.Value)
                    : g.ByRule.ToDictionary(kv => kv.Key, kv => kv.Value)
            }).ToArray(),
            conservationAnchors = anchors,
            helperCandidates = now.HelperCandidates.Select(h => new { display = h.Display, methods = h.Methods }).ToArray()
        };
        return System.Text.Json.JsonSerializer.Serialize(baseline);
    }
}
