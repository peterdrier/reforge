using System.CommandLine;
using System.Diagnostics;
using System.Text;
using Reforge.Commands;

namespace Reforge.Tests;

/// <summary>
/// <c>--limit</c> is offered only by the commands that truncate by it. It was once recursive on the
/// root, so the rest accepted it, dropped it and exited 0.
/// </summary>
public class LimitOptionScopingTests
{
    private static readonly string[] Honoring =
    [
        "references", "callers", "implementations", "members", "dependencies", "injected",
        "inheritors", "call-chain", "usages", "parameters", "dbset-usage", "ownership-violations",
        "service-map", "health", "audit-auth", "audit-cache", "audit-immutable", "audit-ef",
        "audit-surface", "audit-downstream", "misplaced", "history"
    ];

    public static TheoryData<string> HonoringCommands => new(Honoring);

    public static TheoryData<string> OtherCommands =>
        new(CommandRegistry.Specs.Select(s => s.Name).Except(Honoring));

    /// <summary>The root as both hosts declare it: <c>--limit</c> reaches only commands that add it.</summary>
    private static (RootCommand Root, Option<int?> Limit) BuildRoot()
    {
        var solution = new Option<string?>("--solution") { Recursive = true };
        var format = new Option<OutputFormat>("--format") { DefaultValueFactory = _ => OutputFormat.Compact, Recursive = true };
        var limit = new Option<int?>("--limit");

        var root = new RootCommand { solution, format };
        foreach (var command in CommandRegistry.CreateAll(new CommandOptions(solution, format, limit)))
            root.Add(command);
        return (root, limit);
    }

    [Theory]
    [MemberData(nameof(HonoringCommands))]
    public void CommandThatTruncates_AcceptsLimit(string name)
    {
        var (root, limit) = BuildRoot();

        var parse = root.Parse([name, "--limit", "3"]);

        // Missing positional arguments are errors too; only the ones about --limit matter here.
        Assert.DoesNotContain(parse.Errors, e => e.Message.Contains("--limit", StringComparison.Ordinal));
        Assert.Equal(3, parse.GetValue(limit));
    }

    [Theory]
    [MemberData(nameof(OtherCommands))]
    public void CommandThatDoesNotTruncate_DoesNotOfferLimit(string name)
    {
        var (root, limit) = BuildRoot();

        var command = root.Subcommands.Single(c => c.Name == name);

        Assert.DoesNotContain(limit, command.Options);
    }

    /// <summary>The cold host, as a process: Program declares its own root.</summary>
    [Theory]
    [InlineData("surface-score", "--limit", "3")]
    [InlineData("section-shape", "--limit", "3")]
    [InlineData("snapshot", "--limit", "3")]
    [InlineData("cycles", "--limit", "3")]
    [InlineData("--limit", "3", "cycles")]
    public async Task ColdHost_RejectsLimit_WithNonZeroExit(params string[] args)
    {
        // A fresh empty directory, so no running server's port file is found above it.
        var directory = Directory.CreateTempSubdirectory("reforge-limit-");
        try
        {
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(typeof(CommandRegistry).Assembly.Location);
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await stdout;
            await process.WaitForExitAsync();

            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("--limit", stderr, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>The hot server declares its own root too.</summary>
    [Theory]
    [InlineData("surface-score")]
    [InlineData("section-shape")]
    [InlineData("snapshot")]
    [InlineData("cycles")]
    public async Task HotHost_RejectsLimit_WithNonZeroExit(string name)
    {
        var request = ServerClient.FormatRequest(Directory.GetCurrentDirectory(), [name, "--limit", "3"]);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(request));
        using var reader = new StreamReader(stream);
        using var cts = new CancellationTokenSource();

        var result = await ServeCommand.RunRequestAsync(reader, cts);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--limit", result.Stderr, StringComparison.Ordinal);
    }
}
