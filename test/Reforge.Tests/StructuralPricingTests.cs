namespace Reforge.Tests;

/// <summary>
/// Rules that read structure instead of spelling: a flag priced by whether it steers a write, and a
/// guard that counts as a bag's behaviour only once something calls it.
/// </summary>
public class StructuralPricingTests
{
    private static readonly SurfaceScoreConfig Defaults = SurfaceScoreConfig.Default();

    // ---------------- Flags ----------------

    private static async Task<ScoreReport> Publisher(string members, string extraTypes = "") => await AdhocProjects.ScoreAsync(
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

    [Fact]
    public async Task AThreeValueEnumAWriteBranchesOn_IsAModeWhateverItIsCalled_AndCostsWhatTheFlagDid()
    {
        var report = await Publisher(
            "public void Publish(int id, Notice notify) { _published.Add(id); if (notify == Notice.Send) _notified++; }",
            "public enum Notice { Skip, Send, Unset }");

        Assert.Equal(0, FlagPoints(report));
        Assert.Equal(Defaults.BooleanParameterWritePoints, report.Points("mutationModeParameter"));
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
