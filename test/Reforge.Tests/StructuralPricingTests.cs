namespace Reforge.Tests;

/// <summary>
/// Rules that read structure instead of spelling: a flag priced by whether it steers a write, and a
/// guard that counts as a bag's behaviour only once something calls it.
/// </summary>
public class StructuralPricingTests
{
    private static readonly SurfaceScoreConfig Defaults = SurfaceScoreConfig.Default();

    // ---------------- Flags ----------------

    private static Task<ScoreReport> Publisher(string members, string extraTypes = "", SurfaceScoreConfig? config = null) =>
        AdhocProjects.ScoreAsync(config ?? Defaults,
        new AdhocProject("Fx.News", $$"""
            using System.Collections.Generic;
            namespace Fx.News
            {
                {{extraTypes}}
                public sealed class Publisher
                {
                    private readonly List<int> _published = new();
                    private int _notified;
                    public bool Loud { get; private set; }
                    {{members}}
                }
            }
            """, []));

    private static int FlagPoints(ScoreReport report) => report.Points("booleanParameter");

    [Fact]
    public async Task AFlagThatSteersAWrite_PaysForTheOperationItHides()
    {
        var report = await Publisher("public void Publish(int id, bool notify) { _published.Add(id); if (notify) _notified++; }");

        var entry = Assert.Single(report.Entries("booleanParameter"));
        Assert.Equal(Defaults.BooleanParameterWritePoints, entry.Points);
        Assert.Contains("steers a write", entry.Detail);
    }

    [Theory]
    // A read may branch on a flag: a selector steering a projection is not a second operation.
    [InlineData("public int Count(bool loudOnly) => loudOnly ? _notified : _published.Count;")]
    // A write that only stores the flag carries data, not a mode.
    [InlineData("public void SetLoud(bool loud) { Loud = loud; _published.Add(0); }")]
    public async Task AFlagOnAReadOrOneAWriteOnlyStores_PaysTheWeight(string member)
    {
        var report = await Publisher(member);

        Assert.Equal(Defaults.Weight("booleanParameter"), FlagPoints(report));
    }

    [Fact]
    public async Task HandingTheFlagToAnotherMemberOfTheType_IsStillSteering()
    {
        var report = await Publisher("""
            public void Publish(int id, bool notify) => Store(id, notify);
            private void Store(int id, bool notify) { _published.Add(id); if (notify) _notified++; }
            """);

        Assert.Equal(Defaults.BooleanParameterWritePoints, FlagPoints(report));
    }

    [Theory]
    [InlineData("bool notify", "notify")]
    [InlineData("bool? notify", "notify == true")]
    [InlineData("Notice notify", "notify == Notice.Send")]
    public async Task TheSameChoiceUnderAnotherSpelling_PaysTheSame(string parameter, string test)
    {
        var report = await Publisher(
            $"public void Publish(int id, {parameter}) {{ _published.Add(id); if ({test}) _notified++; }}",
            "public enum Notice { Skip, Send }");

        Assert.Equal(Defaults.BooleanParameterWritePoints, FlagPoints(report));
        Assert.Equal(0, report.Points("mutationModeParameter"));
    }

    [Theory]
    [InlineData("bool notify", "notify", "booleanParameter", "")]
    [InlineData("Notice notify", "notify == Notice.Send", "mutationModeParameter", "public enum Notice { Skip, Send, Unset }")]
    [InlineData("Extras extras", "extras.HasFlag(Extras.Notify)", "flagsControlFlow",
        "[System.Flags] public enum Extras { None = 0, Notify = 1, Pin = 2 }")]
    public async Task DataReturningSelectors_ChargeTheSameForWrites_AndExemptReads(string parameter, string test,
        string rule, string extraTypes)
    {
        var report = await Publisher(
            $"public int Publish({parameter}) {{ if ({test}) _notified++; return _notified; }}"
            + $"public int Count({parameter}) => {test} ? _notified : _published.Count;",
            extraTypes);

        Assert.Equal("Publish", Assert.Single(report.Entries("exportedWriteMethod")).Symbol);
        Assert.Equal("Count", Assert.Single(report.Entries("exportedReadMethod")).Symbol);
        var charges = report.Entries(rule).ToList();
        Assert.Equal(Defaults.BooleanParameterWritePoints, Assert.Single(charges, e => e.Symbol == "Publish").Points);
        if (rule == "booleanParameter")
            Assert.Equal(Defaults.Weight(rule), Assert.Single(charges, e => e.Symbol == "Count").Points);
        else
            Assert.DoesNotContain(charges, e => e.Symbol == "Count");
    }

    [Theory]
    [InlineData("bool notify", "notify", "booleanParameter", "")]
    [InlineData("Notice notify", "notify == Notice.Send", "mutationModeParameter", "public enum Notice { Skip, Send, Unset }")]
    [InlineData("Extras extras", "extras.HasFlag(Extras.Notify)", "flagsControlFlow",
        "[System.Flags] public enum Extras { None = 0, Notify = 1, Pin = 2 }")]
    public async Task ExplicitImplementation_SuppliesWriteEvidenceToThePublishedSelector(string parameter, string test,
        string rule, string extraTypes)
    {
        var report = await AdhocProjects.ScoreAsync(new AdhocProject("Fx.News", $$"""
            {{extraTypes}}
            public interface IPublisher<T> { T Publish({{parameter}}); }
            internal sealed class Publisher : IPublisher<int>
            {
                private int _notified;
                int IPublisher<int>.Publish({{parameter}}) { if ({{test}}) _notified++; return _notified; }
            }
            """, []));

        Assert.Equal("Publish", Assert.Single(report.Entries("exportedWriteMethod")).Symbol);
        var selector = Assert.Single(report.Entries(rule));
        Assert.Equal("Publish", selector.Symbol);
        Assert.Equal(Defaults.BooleanParameterWritePoints, selector.Points);
    }

    [Fact]
    public async Task AnEnumAWriteOnlyStores_IsNotAMode()
    {
        var report = await Publisher(
            "public Notice Last { get; private set; } public void Remember(int id, Notice notice) { Last = notice; _published.Add(id); }",
            "public enum Notice { Skip, Send, Unset }");

        Assert.Equal(0, report.Points("mutationModeParameter"));
    }

    [Fact]
    public async Task EnumMode_UsesTheConfiguredWriteSelectorPrice()
    {
        var config = SurfaceScoreConfig.Default();
        config.BooleanParameterWritePoints = 31;
        var report = await Publisher("public int Publish(Notice notify) { if (notify == Notice.Send) _notified++; return _notified; }",
            "public enum Notice { Skip, Send, Unset }", config);

        Assert.Equal(config.BooleanParameterWritePoints, report.Points("mutationModeParameter"));
    }

    [Fact]
    public async Task AnInterfaceMethod_TakesTheFlagPriceOfItsImplementation()
    {
        var report = await AdhocProjects.ScoreAsync(
            new AdhocProject("Fx.News", """
                using System.Collections.Generic;
                namespace Fx.News
                {
                    public interface IPublisher { void Publish(int id, bool notify); int Count(bool loudOnly); }
                    internal sealed class Publisher : IPublisher
                    {
                        private readonly List<int> _published = new();
                        private int _notified;
                        public void Publish(int id, bool notify) { _published.Add(id); if (notify) _notified++; }
                        public int Count(bool loudOnly) => loudOnly ? _notified : _published.Count;
                    }
                }
                """, []));

        Assert.Equal(
            new[] { Defaults.Weight("booleanParameter"), Defaults.BooleanParameterWritePoints },
            report.Entries("booleanParameter").Select(e => e.Points).Order());
    }

    [Fact]
    public async Task EachFlagsTest_CostsWhatABoolSteeringTheWriteDoes()
    {
        const string Flags = "[System.Flags] public enum Extras { None = 0, Notify = 1, Pin = 2, Archive = 4 }";
        var packed = await Publisher("""
            public void Publish(int id, Extras extras)
            {
                _published.Add(id);
                if (extras.HasFlag(Extras.Notify)) _notified++;
                if (extras.HasFlag(Extras.Pin)) _notified += 2;
                if (extras.HasFlag(Extras.Archive)) _notified += 4;
            }
            """, Flags);
        var unpacked = await Publisher("""
            public void Publish(int id, bool notify, bool pin, bool archive)
            {
                _published.Add(id);
                if (notify) _notified++;
                if (pin) _notified += 2;
                if (archive) _notified += 4;
            }
            """);

        Assert.Equal(3 * Defaults.BooleanParameterWritePoints, packed.Points("flagsControlFlow"));
        Assert.Equal(3 * Defaults.BooleanParameterWritePoints, FlagPoints(unpacked));
        // Unpacking only adds the two parameters; it does not get cheaper.
        Assert.True(unpacked.Total >= packed.Total, $"unpacked {unpacked.Total} < packed {packed.Total}");
    }

    // ---------------- A guard on a parameter bag ----------------

    private static Task<ScoreReport> Booking(string book) => AdhocProjects.ScoreAsync(
        new AdhocProject("Fx.Camp", $$"""
            using System;
            namespace Fx.Camp
            {
                public sealed record BookingInput(int CamperId, int CabinId, DateOnly Arrives, DateOnly Departs)
                {
                    public void Validate() { if (CamperId <= 0) throw new ArgumentOutOfRangeException(nameof(CamperId)); }
                }
                public sealed class BookingService
                {
                    public string Book(BookingInput input) { {{book}} return $"{input.CamperId}@{input.CabinId}"; }
                }
            }
            """, []));

    [Theory]
    [InlineData("", true)]
    [InlineData("input.Validate();", false)]
    public async Task AGuardIsABagsBehaviour_OnceSomethingCallsIt(string call, bool bagCharged)
    {
        var report = await Booking(call);

        Assert.Equal(bagCharged, report.Entries("parameterBagInput").Any());
    }
}
