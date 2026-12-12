using System.Text.Json;

namespace Reforge.Tests;

/// <summary>
/// The two-axis verdict of <see cref="SurfaceScoreBaseline"/>: when neither axis is worse, the two
/// bounded trades it accepts (a clean split, a coupling fix), and everything it must keep refusing.
/// Each case is the per-rule delta of a change, scored under the default weights.
/// </summary>
public class SurfaceScoreBaselineGateTests
{
    private static readonly string[] Shape =
        { "methodComplexity", "methodCount", "actionDispatcher", "mutationModeParameter", "flagsControlFlow", "sectionSize", "classSize" };

    /// <summary>
    /// A baseline holding 1,000,000 of every rule the delta names, and a current report holding that
    /// plus the delta, so a rule can fall as well as rise.
    /// </summary>
    private static BaselineComparison Compare(params (string Rule, int Delta)[] delta)
    {
        const int Start = 1_000_000;
        var before = delta.ToDictionary(d => d.Rule, _ => Start);
        var now = new ScoreReport();
        foreach (var (rule, d) in delta) now.ByRule[rule] = Start + d;
        now.SurfaceTotal = now.ByRule.Where(kv => !Shape.Contains(kv.Key)).Sum(kv => kv.Value);
        now.ImplementationShapeTotal = now.ByRule.Where(kv => Shape.Contains(kv.Key)).Sum(kv => kv.Value);
        now.Total = now.SurfaceTotal + now.ImplementationShapeTotal;

        int surface = before.Where(kv => !Shape.Contains(kv.Key)).Sum(kv => kv.Value);
        int shape = before.Where(kv => Shape.Contains(kv.Key)).Sum(kv => kv.Value);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                scoringVersion = SurfaceScoreBaseline.ScoringVersion,
                total = surface + shape,
                surfaceTotal = surface,
                implementationShapeTotal = shape,
                byRule = before,
                build = new { degraded = false, appearsUnbuilt = false },
                conservationAnchors = Array.Empty<object>()
            }));
            return SurfaceScoreBaseline.Compare(now, path);
        }
        finally { File.Delete(path); }
    }

    private static string Verdict(params (string Rule, int Delta)[] delta) => Compare(delta).Solution.Verdict;

    [Fact]
    public void AcceptedTrades_NameTheException()
    {
        Assert.Equal("cleanSplit", Compare(("sectionSize", -600), ("exportedReadMethod", 12)).Solution.TradeReason);
        Assert.Equal("couplingFix", Compare(("crossSectionRepository", -75), ("methodCount", 3)).Solution.TradeReason);
        Assert.Null(Compare(("methodCount", -3)).Solution.TradeReason);
    }

    [Fact]
    public void ConfigStamp_IgnoresKeyOrderAndCasing_ButIncludesEffectiveValues()
    {
        var defaults = SurfaceScoreConfig.Default();
        var current = SurfaceScoreConfig.Default();
        current.Weights = current.Weights.Reverse().ToDictionary(p => p.Key.ToUpperInvariant(), p => p.Value, StringComparer.OrdinalIgnoreCase);
        current.Classifications = current.Classifications.Reverse().ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var stamp = SectionSnapshotAnalyzer.ConfigHash(defaults);
        Assert.Equal(stamp, SectionSnapshotAnalyzer.ConfigHash(current));
        current.Weights["methodCount"] = 0;
        Assert.NotEqual(stamp, SectionSnapshotAnalyzer.ConfigHash(current));
    }

    [Theory]
    [InlineData("solution", "abc", null)]
    [InlineData("group:Gate", "abc", "baseline-scope")]
    [InlineData("solution", "other", "baseline-config")]
    [InlineData("solution", null, "baseline-config")]
    public void IncompatibleBaseline_CannotProduceAVerdict(string scope, string? configHash, string? expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                scoringVersion = SurfaceScoreBaseline.ScoringVersion, scope, configHash,
                groups = Array.Empty<object>(), surfaceTotal = 0, implementationShapeTotal = 0, byRule = new { }
            }));
            var report = new ScoreReport { ConfigHash = "abc" };
            var comparison = SurfaceScoreBaseline.CompareIfCompatible(report, path);
            if (expected is null) Assert.Equal("neutral", comparison!.Solution.Verdict);
            else
            {
                Assert.Null(comparison);
                Assert.Equal(expected, Assert.Single(report.Diagnostics).Code);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MalformedReport_ReturnsDiagnosticsFromBothPublicChecksAndTheCliGate()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{");
            Assert.Contains("Cannot read baseline", SurfaceScoreBaseline.VersionMismatch(path));
            Assert.Contains("Cannot read baseline", SurfaceScoreBaseline.ModeMismatch(path, false));
            var report = new ScoreReport();
            Assert.Null(SurfaceScoreBaseline.CompareIfCompatible(report, path));
            Assert.Equal("baseline-invalid", Assert.Single(report.Diagnostics).Code);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MissingGroupDespiteSolutionLabel_DoesNotProduceAVerdict()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                scoringVersion = SurfaceScoreBaseline.ScoringVersion, scope = "solution", configHash = "abc",
                groups = Array.Empty<object>(), surfaceTotal = 12, implementationShapeTotal = 0,
                byRule = new { exportedWriteMethod = 12 }
            }));
            var report = new ScoreReport { ConfigHash = "abc" };
            Assert.Null(SurfaceScoreBaseline.CompareIfCompatible(report, path));
            Assert.Equal("baseline-invalid", Assert.Single(report.Diagnostics).Code);
        }
        finally { File.Delete(path); }
    }

    // ---------------- Neither axis worse ----------------

    [Fact]
    public void NeitherAxisWorse_IsImproved() =>
        Assert.Equal("improved", Verdict(("exportedWriteMethod", -12), ("methodComplexity", -4)));

    [Fact]
    public void NothingMoved_IsNeutral() =>
        Assert.Equal("neutral", Verdict(("exportedWriteMethod", 0), ("methodComplexity", 0)));

    [Fact]
    public void BothAxesWorse_IsRegressed() =>
        Assert.Equal("regressed", Verdict(("exportedWriteMethod", 12), ("methodCount", 6)));

    // ---------------- Clean split: surface up, shape down ----------------

    [Fact]
    public void SplittingA200kSectionAlongACleanSeam_IsImproved() =>
        Assert.Equal("improved", Verdict(("sectionSize", -600), ("crossSectionReadInterface", 6), ("exportedReadMethod", 12)));

    [Fact]
    public void SplittingA400kSectionAlongAFullServiceSeam_IsImproved() =>
        Assert.Equal("improved", Verdict(("sectionSize", -1698),
            ("crossSectionFullService", 48), ("exportedReadMethod", 16), ("exportedWriteMethod", 24)));

    [Fact]
    public void SplittingADispatcherIntoItsOperations_IsImproved() =>
        Assert.Equal("improved", Verdict(("exportedWriteMethod", 24), ("actionDispatcher", -140), ("methodComplexity", -1)));

    [Fact]
    public void SplittingABoolFlagDispatcher_IsImproved() =>
        Assert.Equal("improved", Verdict(("booleanParameter", -3), ("exportedWriteMethod", 12), ("actionDispatcher", -42), ("methodComplexity", -2)));

    [Fact]
    public void ASplitWhoseSeamCostsMoreThanAQuarterOfTheShapeRemoved_IsRegressed() =>
        // An 80k section cut in two along a typical seam: 60 points of size for 96 of surface.
        Assert.Equal("regressed", Verdict(("sectionSize", -60),
            ("crossSectionFullService", 48), ("exportedReadMethod", 16), ("exportedWriteMethod", 24)));

    [Theory]
    [InlineData(25, -100, "improved")]
    [InlineData(26, -100, "regressed")]
    public void TheSplitBoundIsAQuarter(int surface, int shape, string expected) =>
        Assert.Equal(expected, Verdict(("exportedReadMethod", surface), ("sectionSize", shape)));

    [Theory]
    [InlineData("crossSectionRepository")]
    [InlineData("crossSectionConcreteService")]
    [InlineData("mutualSectionDependency")]
    [InlineData("duplicateDbSetOwner")]
    [InlineData("oneImplementationInterface")]
    [InlineData("exportedUnusedExternally")]
    [InlineData("booleanParameter")]
    [InlineData("parameterBagInput")]
    public void ASplitThatAddsAnythingButSeamSurface_IsRegressed(string rule) =>
        // Well inside the bound; refused for what it publishes, not for how much.
        Assert.Equal("regressed", Verdict(("sectionSize", -5000), ("exportedReadMethod", 40), (rule, 20)));

    [Fact]
    public void APrematureSplitBelowTheAllowance_IsRegressed() =>
        // Nothing to shed: a 40k section pays no sectionSize, so the seam is all there is.
        Assert.Equal("regressed", Verdict(("crossSectionReadInterface", 6), ("exportedReadMethod", 12), ("sectionSize", 0)));

    // ---------------- Coupling fix: surface down, shape up ----------------

    [Fact]
    public void ReplacingACrossSectionRepositoryWithAReadInterfaceMethod_IsImproved() =>
        Assert.Equal("improved", Verdict(("crossSectionRepository", -75),
            ("crossSectionReadInterface", 6), ("exportedReadMethod", 4), ("methodCount", 3)));

    [Fact]
    public void ReplacingADuplicateDbSetOwnerWithAReadInterfaceMethod_IsImproved() =>
        Assert.Equal("improved", Verdict(("duplicateDbSetOwner", -20), ("projectReference", -5),
            ("crossSectionReadInterface", 6), ("exportedReadMethod", 4), ("methodCount", 3)));

    [Theory]
    [InlineData(6, "improved")]   // 24 dependency points removed (repository 30 less read interface 6): a quarter is 6
    [InlineData(7, "traded")]
    public void TheCouplingFixBoundIsAQuarterOfTheDependencyPointsRemoved(int addedCode, string expected) =>
        Assert.Equal(expected, Verdict(("crossSectionRepository", -30), ("crossSectionReadInterface", 6), ("methodCount", addedCode)));

    [Fact]
    public void CopyingLogicToDropAReference_StaysTraded() =>
        Assert.Equal("traded", Verdict(("projectReference", -5), ("exportedUnusedExternally", 2), ("methodCount", 3)));

    [Fact]
    public void CopyingAQueryToTouchAnotherSectionsTable_StaysTraded() =>
        // The repository is gone and a second owner of the table arrived with it.
        Assert.Equal("traded", Verdict(("crossSectionRepository", -75), ("duplicateDbSetOwner", 20), ("methodCount", 3)));

    [Fact]
    public void ASurfaceDropWithNoDependencyBehindIt_StaysTraded() =>
        // A throwing Validate() on a parameter bag: bag and DTO charges fall, two declarations arrive.
        Assert.Equal("traded", Verdict(("parameterBagInput", -20), ("publicDtoType", -5), ("dtoScalarProperty", -5),
            ("exportedReadMethod", 4), ("exportedUnusedExternally", 2), ("methodCount", 3), ("methodComplexity", 2)));

    [Theory]
    [InlineData("actionDispatcher")]
    [InlineData("mutationModeParameter")]
    [InlineData("flagsControlFlow")]
    [InlineData("classSize")]
    [InlineData("sectionSize")]
    public void ACouplingFixThatAddsAnythingButNewCode_StaysTraded(string rule) =>
        Assert.Equal("traded", Verdict(("crossSectionRepository", -750), (rule, 3)));

    // ---------------- Merges ----------------

    [Fact]
    public void MergingTwoSmallSectionsUnderTheAllowance_IsImproved() =>
        Assert.Equal("improved", Verdict(("crossSectionReadInterface", -6), ("exportedReadMethod", -12), ("sectionSize", 0)));

    [Theory]
    [InlineData(-18, 20)]            // two 30k sections, clean seam
    [InlineData(-96, 600)]           // two 100k sections, typical seam
    [InlineData(-175, 1160)]         // two 150k sections, messy seam
    [InlineData(-12_582, 125_943)]   // Humans collapsed into one assembly
    [InlineData(-40_567, 31_408)]    // nopCommerce's two largest assemblies: the total falls, the verdict must not follow
    public void AMergeThatRaisesSectionSize_IsNeverImproved(int surface, int sectionSize) =>
        Assert.Equal("traded", Verdict(("crossSectionConcreteService", surface), ("sectionSize", sectionSize)));

    [Fact]
    public void AMergeIsRefusedHoweverSmallTheSizeRise() =>
        Assert.Equal("traded", Verdict(("crossSectionRepository", -7500), ("exportedWriteMethod", -6000), ("sectionSize", 1)));

    // ---------------- Reporting ----------------

    [Fact]
    public void ATradeThatIsRefused_IsListedAsSuspicious_AndAnAcceptedOneIsNot()
    {
        var refused = Compare(("crossSectionConcreteService", -96), ("sectionSize", 600));
        Assert.False(refused.Solution.Improvement);
        Assert.Contains(refused.Suspicious, s => s.Scope == "solution" && !s.Improvement);

        var accepted = Compare(("crossSectionRepository", -75), ("crossSectionReadInterface", 6), ("exportedReadMethod", 4), ("methodCount", 3));
        Assert.True(accepted.Solution.Improvement);
        Assert.DoesNotContain(accepted.Suspicious, s => s.Scope == "solution");
    }

    [Fact]
    public void ABaselineWithoutPerRuleTotals_GetsNoTrade()
    {
        // The same clean split as above, against a baseline that cannot say what moved.
        var now = new ScoreReport { SurfaceTotal = 118, ImplementationShapeTotal = 400, Total = 518 };
        now.ByRule["exportedReadMethod"] = 118;
        now.ByRule["sectionSize"] = 400;
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "total": 1100, "surfaceTotal": 100, "implementationShapeTotal": 1000 }""");
            Assert.Equal("regressed", SurfaceScoreBaseline.Compare(now, path).Solution.Verdict);
        }
        finally { File.Delete(path); }
    }
}
