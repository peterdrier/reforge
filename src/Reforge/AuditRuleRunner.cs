using System.CommandLine;
using System.Diagnostics;
using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>
/// An audit that is a predicate over production syntax: it looks at one document at a time and
/// appends what it finds. <see cref="AuditRuleRunner"/> does everything around that.
/// </summary>
internal interface IAuditRule
{
    /// <summary>The CLI command name, also the <c>command</c> of the output.</summary>
    string Command { get; }

    /// <summary>What the output says the findings are of.</summary>
    string Subject { get; }

    string TelemetryArgs { get; }

    /// <summary>True when only the first finding at a file, line and column is kept.</summary>
    bool OnePerLocation { get; }

    void Check(SolutionDocument document, string solutionDir, List<ResultEntry> findings, CancellationToken ct);
}

/// <summary>
/// The sweep the audit commands share: open the solution, walk its production documents, apply one
/// rule, then limit, print and log.
/// </summary>
internal static class AuditRuleRunner
{
    public static void SetAction(
        Command command,
        Option<string?> solutionOption,
        Option<OutputFormat> formatOption,
        Option<int?> limitOption,
        Func<ParseResult, IAuditRule> createRule)
    {
        command.SetAction((parseResult, ct) => RunAsync(
            createRule(parseResult),
            parseResult.GetValue(solutionOption),
            parseResult.GetValue(formatOption),
            parseResult.GetValue(limitOption),
            ct));
    }

    private static async Task RunAsync(
        IAuditRule rule, string? solutionPath, OutputFormat format, int? limit, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(solutionPath);
        using (handle)
        {
            var solutionDir = LocationHelper.GetSolutionDirectory(solution);
            var results = new List<ResultEntry>();

            await foreach (var document in SolutionWalker.ProductionDocumentsAsync(solution, ct))
                rule.Check(document, solutionDir, results, ct);

            if (rule.OnePerLocation)
                results = results.DistinctBy(e => (e.File, e.Line, e.Column)).ToList();

            int? totalBeforeLimit = null;
            if (limit.HasValue && results.Count > limit.Value)
            {
                totalBeforeLimit = results.Count;
                results = results.Take(limit.Value).ToList();
            }

            OutputFormatter.WriteResults(rule.Command, rule.Subject, results, format, r => r, totalBeforeLimit);

            sw.Stop();
            Telemetry.Log(rule.Command, rule.TelemetryArgs, totalBeforeLimit ?? results.Count, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>A finding at <paramref name="location"/>, in 1-based solution-relative coordinates.</summary>
    public static ResultEntry Finding(Location location, string solutionDir, string context, string containingSymbol)
    {
        var lineSpan = location.GetLineSpan();
        return new ResultEntry(
            LocationHelper.NormalizePath(lineSpan.Path, solutionDir),
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.StartLinePosition.Character + 1,
            context,
            containingSymbol);
    }

    /// <summary>A finding whose context is the source line itself followed by what is wrong with it.</summary>
    public static ResultEntry SourceLineFinding(SyntaxNode node, string solutionDir, string description)
    {
        var location = node.GetLocation();
        var line = location.GetLineSpan().StartLinePosition.Line;
        var sourceLine = node.SyntaxTree.GetText().Lines[line].ToString().Trim();
        return Finding(location, solutionDir, $"{sourceLine} -- {description}", "");
    }
}
