using System.CommandLine;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Reforge;

/// <summary>What a transform proposes, or why it proposes nothing.</summary>
internal abstract record TransformResult;

/// <param name="After">
/// The solution with the transform applied. Its changed documents are the source edits, and it is
/// what gets compiled to verify them.
/// </param>
/// <param name="FileEdits">Edits to files the solution does not hold as documents, such as a csproj.</param>
internal sealed record TransformPlan(Solution After, IReadOnlyList<FileEdit> FileEdits) : TransformResult
{
    public TransformPlan(Solution after) : this(after, []) { }
}

internal sealed record TransformRefusal(string Message) : TransformResult;

/// <summary>One file's whole text before and after, by absolute path.</summary>
internal sealed record FileEdit(string Path, string OldText, string NewText);

internal sealed record CompileError(string File, int Line, string Id, string Message)
{
    public override string ToString() => $"{File}:{Line}: {Id} {Message}";
}

internal sealed record FileDiff(string File, string Diff);

/// <param name="Message">Why nothing was written, when the reason is not <paramref name="CompileErrors"/>.</param>
internal sealed record TransformReport(
    bool Applied, IReadOnlyList<FileDiff> Edits, IReadOnlyList<CompileError> CompileErrors, string? Message)
{
    public int ExitCode => Message is null && CompileErrors.Count == 0 ? 0 : 1;
}

/// <summary>
/// The pipeline every transform shares: resolve → compute a new <see cref="Solution"/> →
/// compile-verify it in memory → print a diff, and only with <c>--apply</c> write the files.
/// Nothing touches disk until the edited solution compiles with no error the original lacked, and
/// a write that fails part-way restores the files already written.
/// </summary>
internal static class TransformRunner
{
    private const int DiffContext = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Diffs are full of <, > and quotes; escaping them as \u003C would garble the code they show.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static Option<bool> ApplyOption() => new("--apply")
    {
        Description = "Write the changes. Without it the command only prints the diff it would apply."
    };

    /// <summary>Opens the solution, plans, verifies, reports and (with <paramref name="apply"/>) writes.</summary>
    /// <returns>The process exit code: non-zero when the transform was refused or could not be written.</returns>
    public static async Task<int> RunAsync(string command, string? solutionPath, string args, OutputFormat format,
        bool apply, Func<Solution, CancellationToken, Task<TransformResult>> plan, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(solutionPath);
        using (handle)
        {
            var report = await ExecuteAsync(solution, await plan(solution, ct), apply, ct);
            Write(command, report, apply, format, Console.Out, Console.Error);
            Telemetry.Log(command, apply ? $"{args} --apply" : args, report.Edits.Count, sw.ElapsedMilliseconds);
            return report.ExitCode;
        }
    }

    /// <summary>Reports a refusal decided before any solution was opened.</summary>
    public static int Refuse(string command, string message, OutputFormat format)
    {
        Write(command, new TransformReport(false, [], [], message), apply: false, format, Console.Out, Console.Error);
        return 1;
    }

    /// <summary>
    /// Resolves <paramref name="query"/> the way the query commands do and hands the one symbol to
    /// <paramref name="body"/>; a missing or ambiguous symbol becomes a refusal. Only a symbol
    /// declared in the solution can be transformed, so of several candidates the one in source
    /// (and satisfying <paramref name="prefer"/>) wins over same-named metadata types.
    /// </summary>
    public static async Task<TransformResult> ResolveThenAsync(Solution solution, string query,
        Func<ISymbol, Task<TransformResult>> body, Func<ISymbol, bool>? prefer = null) =>
        await SymbolResolution.ResolveOrExplainAsync(solution, query,
            s => s.Locations.Any(l => l.IsInSource) && (prefer is null || prefer(s))) switch
        {
            SymbolResolution.Found found => await body(found.Symbol),
            SymbolResolution.Failed failed => new TransformRefusal(failed.Message),
            var other => throw new UnreachableException(other.GetType().Name)
        };

    /// <summary>Verifies a plan against <paramref name="before"/> and, if asked and it is clean, writes it.</summary>
    /// <param name="write">Replaces the file writer; tests use it to fail a write part-way.</param>
    public static async Task<TransformReport> ExecuteAsync(Solution before, TransformResult result, bool apply,
        CancellationToken ct, Action<string, byte[]>? write = null)
    {
        if (result is TransformRefusal refusal)
            return new TransformReport(false, [], [], refusal.Message);

        var plan = (TransformPlan)result;
        var after = await PropagateToLinkedDocumentsAsync(before, plan.After, ct);
        var dir = LocationHelper.GetSolutionDirectory(before);

        var documentEdits = await DocumentEditsAsync(before, after, ct);
        if (documentEdits.Conflict is { } conflict)
            return new TransformReport(false, [], [], conflict);

        var edits = documentEdits.Edits.Concat(plan.FileEdits)
            .Where(e => e.OldText != e.NewText)
            .OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        var diffs = edits
            .Select(e => new FileDiff(LocationHelper.NormalizePath(e.Path, dir), UnifiedDiff(e.OldText, e.NewText)))
            .ToList();

        var errors = await NewCompileErrorsAsync(before, after, dir, ct);
        if (errors.Count > 0 || !apply || edits.Count == 0)
            return new TransformReport(false, diffs, errors, null);

        var failure = WriteAll(edits, write ?? WriteAtomically);
        return new TransformReport(failure is null, diffs, [], failure);
    }

    // ---------------- Edits ----------------

    /// <summary>
    /// Gives each linked copy of an edited file (the same file compiled once per target framework)
    /// the same text, so every target is verified and the file is written once.
    /// </summary>
    private static async Task<Solution> PropagateToLinkedDocumentsAsync(Solution before, Solution after, CancellationToken ct)
    {
        foreach (var id in ChangedDocumentIds(before, after))
        {
            var text = await after.GetDocument(id)!.GetTextAsync(ct);
            foreach (var linked in after.GetDocument(id)!.GetLinkedDocumentIds())
            {
                if (before.GetDocument(linked) is not { } original || after.GetDocument(linked) is not { } copy) continue;
                if ((await original.GetTextAsync(ct)).ContentEquals(await copy.GetTextAsync(ct)))
                    after = after.WithDocumentText(linked, text);
            }
        }
        return after;
    }

    private static List<DocumentId> ChangedDocumentIds(Solution before, Solution after) =>
        after.GetChanges(before).GetProjectChanges()
            .SelectMany(p => p.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            .ToList();

    private static async Task<(List<FileEdit> Edits, string? Conflict)> DocumentEditsAsync(
        Solution before, Solution after, CancellationToken ct)
    {
        var byPath = new Dictionary<string, FileEdit>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var id in ChangedDocumentIds(before, after))
        {
            var oldDoc = before.GetDocument(id)!;
            if (oldDoc.FilePath is not { } path)
                return ([], $"{oldDoc.Name} would change but has no file on disk; nothing written.");

            var edit = new FileEdit(path, (await oldDoc.GetTextAsync(ct)).ToString(),
                (await after.GetDocument(id)!.GetTextAsync(ct)).ToString());
            if (byPath.TryGetValue(path, out var existing) && existing.NewText != edit.NewText)
                return ([], $"{path} is compiled more than once and the copies were edited differently; nothing written.");
            byPath[path] = edit;
        }
        return (byPath.Values.ToList(), null);
    }

    // ---------------- Compile verification ----------------

    /// <summary>
    /// The errors <paramref name="after"/> has that <paramref name="before"/> did not, over every
    /// project the change touches and every project depending on one. Errors are matched by
    /// id, file and message, not line, since an edit moves the lines below it.
    /// </summary>
    private static async Task<List<CompileError>> NewCompileErrorsAsync(
        Solution before, Solution after, string solutionDirectory, CancellationToken ct)
    {
        var changes = after.GetChanges(before);
        var changed = changes.GetProjectChanges().Select(p => p.ProjectId).ToList();
        var affected = new HashSet<ProjectId>(changed);
        foreach (var id in changed)
        {
            affected.UnionWith(before.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(id));
            affected.UnionWith(after.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(id));
        }

        var result = new List<CompileError>();
        var seen = new HashSet<CompileError>();
        foreach (var id in affected.OrderBy(id => after.GetProject(id)?.Name, StringComparer.Ordinal))
        {
            if (after.GetProject(id) is not { } project) continue;
            var afterErrors = await ErrorsAsync(project, ct);
            if (afterErrors.Count == 0) continue;

            var budget = (before.GetProject(id) is { } original ? await ErrorsAsync(original, ct) : [])
                .GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
            foreach (var error in afterErrors)
            {
                var key = Key(error);
                if (budget.TryGetValue(key, out var left) && left > 0)
                {
                    budget[key] = left - 1;
                    continue;
                }
                var span = error.Location.GetLineSpan();
                var entry = new CompileError(LocationHelper.NormalizePath(span.Path, solutionDirectory),
                    span.StartLinePosition.Line + 1, error.Id, error.GetMessage());
                if (seen.Add(entry)) result.Add(entry);
            }
        }
        return result;

        static (string Id, string Path, string Message) Key(Diagnostic d) =>
            (d.Id, d.Location.GetLineSpan().Path, d.GetMessage());
    }

    private static async Task<List<Diagnostic>> ErrorsAsync(Project project, CancellationToken ct) =>
        (await project.GetCompilationAsync(ct))?.GetDiagnostics(ct)
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToList() ?? [];

    // ---------------- Writing ----------------

    /// <summary>
    /// Reads a file the way <see cref="WriteAll"/> will check it: BOM-detected, otherwise strict
    /// UTF-8. Null with a reason when the file cannot be read or is in an encoding not rewritten.
    /// </summary>
    internal static (string? Text, string? Error) ReadText(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var (encoding, preamble) = DetectEncoding(bytes);
            return (encoding.GetString(bytes, preamble, bytes.Length - preamble), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, $"cannot read {path}: {e.Message}");
        }
        catch (DecoderFallbackException)
        {
            return (null, $"{path} is neither UTF-8 nor BOM-marked UTF-16; reforge does not rewrite it");
        }
    }

    private static (Encoding Encoding, int Preamble) DetectEncoding(byte[] bytes) => bytes switch
    {
        [0xEF, 0xBB, 0xBF, ..] => (new UTF8Encoding(true, throwOnInvalidBytes: true), 3),
        [0xFF, 0xFE, ..] => (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true), 2),
        [0xFE, 0xFF, ..] => (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true), 2),
        _ => (new UTF8Encoding(false, throwOnInvalidBytes: true), 0)
    };

    /// <summary>
    /// Writes every edit or none. Each file is first checked to still hold the text the edit was
    /// computed from and encoded in its own encoding, BOM and line endings; only then is anything
    /// written. A write that fails restores the files already written from their original bytes.
    /// </summary>
    /// <returns>Null on success, else why nothing (or, if a restore failed too, what) was written.</returns>
    private static string? WriteAll(IReadOnlyList<FileEdit> edits, Action<string, byte[]> write)
    {
        var staged = new List<(string Path, byte[] Original, byte[] Updated)>();
        foreach (var edit in edits)
        {
            byte[] original;
            try { original = File.ReadAllBytes(edit.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"Cannot read {edit.Path}: {e.Message}. Nothing written.";
            }

            var (encoding, preamble) = DetectEncoding(original);
            string current;
            try { current = encoding.GetString(original, preamble, original.Length - preamble); }
            catch (DecoderFallbackException)
            {
                return $"{edit.Path} is neither UTF-8 nor BOM-marked UTF-16; reforge does not rewrite it. Nothing written.";
            }
            if (current != edit.OldText)
                return $"{edit.Path} changed on disk since the solution was loaded. Nothing written; run the command again.";

            var updated = original[..preamble].Concat(encoding.GetBytes(MatchLineEndings(edit.OldText, edit.NewText))).ToArray();
            staged.Add((edit.Path, original, updated));
        }

        var written = new List<(string Path, byte[] Original)>();
        foreach (var (path, original, updated) in staged)
        {
            try
            {
                write(path, updated);
                written.Add((path, original));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var unrestored = new List<string>();
                foreach (var (done, bytes) in written)
                {
                    try { write(done, bytes); }
                    catch (Exception again) when (again is IOException or UnauthorizedAccessException) { unrestored.Add(done); }
                }
                return unrestored.Count == 0
                    ? $"Writing {path} failed: {e.Message}. Restored the {written.Count} file(s) already written; nothing changed."
                    : $"Writing {path} failed: {e.Message}. Could not restore: {string.Join(", ", unrestored)}.";
            }
        }
        return null;
    }

    /// <summary>Writes beside the file and renames over it, so a failed write leaves the file whole.</summary>
    private static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = path + ".reforge-tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>
    /// Gives <paramref name="newText"/> the line ending <paramref name="oldText"/> uses throughout.
    /// A file that already mixes endings is left as the edit produced it.
    /// </summary>
    internal static string MatchLineEndings(string oldText, string newText)
    {
        int crlf = 0, lf = 0;
        for (int i = 0; i < oldText.Length; i++)
            if (oldText[i] == '\n')
            {
                if (i > 0 && oldText[i - 1] == '\r') crlf++;
                else lf++;
            }

        if ((crlf == 0) == (lf == 0)) return newText;
        var normalized = newText.Replace("\r\n", "\n", StringComparison.Ordinal);
        return crlf > 0 ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal) : normalized;
    }

    // ---------------- Diff ----------------

    /// <summary>
    /// A unified diff of two texts' lines with <see cref="DiffContext"/> lines of context, without
    /// the file header lines.
    /// </summary>
    internal static string UnifiedDiff(string oldText, string newText)
    {
        var script = DiffLines(SplitLines(oldText), SplitLines(newText));
        var sb = new StringBuilder();
        var changes = Enumerable.Range(0, script.Count).Where(i => script[i].Op != ' ').ToList();

        for (int c = 0; c < changes.Count;)
        {
            int first = changes[c], last = first;
            while (c + 1 < changes.Count && changes[c + 1] - last - 1 <= 2 * DiffContext) last = changes[++c];
            c++;

            int start = Math.Max(0, first - DiffContext), stop = Math.Min(script.Count - 1, last + DiffContext);
            var hunk = script.Skip(start).Take(stop - start + 1).ToList();
            int oldCount = hunk.Count(e => e.Op != '+'), newCount = hunk.Count(e => e.Op != '-');
            int oldStart = script[start].OldLine - (oldCount == 0 ? 1 : 0);
            int newStart = script[start].NewLine - (newCount == 0 ? 1 : 0);

            sb.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
              .Append(" +").Append(newStart).Append(',').Append(newCount).Append(" @@\n");
            foreach (var entry in hunk)
                sb.Append(entry.Op).Append(entry.Text).Append('\n');
        }
        return sb.ToString();
    }

    private static string[] SplitLines(string text)
    {
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <param name="OldLine">The 1-based line in the old text this entry is at (or precedes, for an insert).</param>
    private readonly record struct DiffEntry(char Op, string Text, int OldLine, int NewLine);

    /// <summary>A shortest edit script (Myers) over the lines left once the common ends are trimmed.</summary>
    private static List<DiffEntry> DiffLines(string[] a, string[] b)
    {
        int prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
        int suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;

        var ops = new List<char>();
        ops.AddRange(Enumerable.Repeat(' ', prefix));
        ops.AddRange(Myers(a[prefix..^suffix], b[prefix..^suffix]));
        ops.AddRange(Enumerable.Repeat(' ', suffix));

        var script = new List<DiffEntry>(ops.Count);
        int x = 0, y = 0;
        foreach (var op in ops)
        {
            script.Add(new DiffEntry(op, op == '+' ? b[y] : a[x], x + 1, y + 1));
            if (op != '+') x++;
            if (op != '-') y++;
        }
        return script;
    }

    /// <summary>Bounds the trace the backtrack needs (one array per edit) to about 32 MB.</summary>
    private const int MaxTraceCells = 8_000_000;

    private static List<char> Myers(string[] a, string[] b)
    {
        int n = a.Length, m = b.Length, max = n + m, offset = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        var limit = Math.Min(max, Math.Max(16, MaxTraceCells / v.Length));

        for (int d = 0; d <= limit; d++)
        {
            trace.Add((int[])v.Clone());
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1])
                    ? v[offset + k + 1]
                    : v[offset + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                v[offset + k] = x;
                if (x >= n && y >= m) return Backtrack(trace, n, m, offset);
            }
        }

        // Too far apart to be worth a minimal script: replace the whole middle.
        return [.. Enumerable.Repeat('-', n), .. Enumerable.Repeat('+', m)];
    }

    private static List<char> Backtrack(List<int[]> trace, int x, int y, int offset)
    {
        var ops = new List<char>();
        for (int d = trace.Count - 1; d >= 0; d--)
        {
            var v = trace[d];
            int k = x - y;
            int prevK = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? k + 1 : k - 1;
            int prevX = v[offset + prevK], prevY = prevX - prevK;
            while (x > prevX && y > prevY) { ops.Add(' '); x--; y--; }
            if (d > 0) ops.Add(x == prevX ? '+' : '-');
            x = prevX;
            y = prevY;
        }
        ops.Reverse();
        return ops;
    }

    // ---------------- Output ----------------

    /// <summary>
    /// Writes the report: the diff to <paramref name="stdout"/>, and compile errors and refusals
    /// to <paramref name="stderr"/> — or, as JSON, everything to <paramref name="stdout"/>.
    /// </summary>
    internal static void Write(string command, TransformReport report, bool apply, OutputFormat format,
        TextWriter stdout, TextWriter stderr)
    {
        if (format == OutputFormat.Json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                command,
                applied = report.Applied,
                filesChanged = report.Edits.Count,
                edits = report.Edits.Select(e => new { file = e.File, diff = e.Diff }),
                compileErrors = report.CompileErrors.Select(e => new { file = e.File, line = e.Line, id = e.Id, message = e.Message }),
                message = report.Message
            }, JsonOptions));
            return;
        }

        if (report.Edits.Count == 0 && report.Message is null)
        {
            stdout.WriteLine("No changes.");
            return;
        }

        if (report.Edits.Count > 0)
        {
            stdout.WriteLine(report switch
            {
                { CompileErrors.Count: > 0 } =>
                    $"Refused: {report.Edits.Count} file(s) would change but introduce {report.CompileErrors.Count} compile error(s); nothing written.",
                { Applied: true } => $"Applied to {report.Edits.Count} file(s).",
                { Message: not null } => $"Not applied: {report.Edits.Count} file(s) would change.",
                _ => $"{report.Edits.Count} file(s) would change{(apply ? "." : " (dry run; --apply writes them).")}"
            });
            foreach (var edit in report.Edits)
            {
                stdout.WriteLine();
                stdout.WriteLine($"--- {edit.File}");
                stdout.WriteLine($"+++ {edit.File}");
                stdout.Write(edit.Diff);
            }
        }

        if (report.CompileErrors.Count > 0)
        {
            stderr.WriteLine($"{report.CompileErrors.Count} new compile error(s):");
            foreach (var error in report.CompileErrors)
                stderr.WriteLine($"  {error}");
        }
        if (report.Message is not null)
            stderr.WriteLine(report.Message);
    }
}
