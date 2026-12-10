using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Reforge.Tests;

/// <summary>
/// A real <c>reforge mcp</c> process must see an edit made on disk after it loaded the workspace.
/// </summary>
public class McpHotReloadTests
{
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReloadTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task McpProcess_SeesAMethodAddedAfterLoad_WithoutRestarting()
    {
        var dir = Directory.CreateTempSubdirectory("reforge-mcp-reload-").FullName;
        try
        {
            var solutionPath = Path.Combine(dir, "Reload.slnx");
            var sourcePath = Path.Combine(dir, "Lib", "Alpha.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            File.WriteAllText(solutionPath, "<Solution>\n  <Project Path=\"Lib/Lib.csproj\" />\n</Solution>\n");
            File.WriteAllText(Path.Combine(dir, "Lib", "Lib.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
            File.WriteAllText(sourcePath, "public class Alpha { public void First() { } }\n");

            await RunSessionAsync(solutionPath, sourcePath);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task RunSessionAsync(string solutionPath, string sourcePath)
    {
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { typeof(McpServer).Assembly.Location, "mcp", "--solution", solutionPath })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            var initialize = await RequestAsync(process, 1, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }
            });
            Assert.Equal("reforge", (string?)initialize["result"]!["serverInfo"]?["name"]);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

            var id = 2;
            var before = await MembersOfAlphaAsync(process, id);
            Assert.Contains("First", before, StringComparison.Ordinal);
            Assert.DoesNotContain("Second", before, StringComparison.Ordinal);

            HotServerProcess.WriteAtomically(sourcePath,
                "public class Alpha { public void First() { } public void Second() { } }\n");

            var waited = Stopwatch.StartNew();
            var after = before;
            while (!after.Contains("Second", StringComparison.Ordinal) && waited.Elapsed < ReloadTimeout)
            {
                await Task.Delay(200);
                after = await MembersOfAlphaAsync(process, ++id);
            }
            Assert.Contains("Second", after, StringComparison.Ordinal);
            Assert.Contains("First", after, StringComparison.Ordinal);

            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}; stderr:\n{await stderr}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task<string> MembersOfAlphaAsync(Process process, int id)
    {
        var response = await RequestAsync(process, id, "tools/call", new JsonObject
        {
            ["name"] = "reforge_members",
            ["arguments"] = new JsonObject { ["type"] = "Alpha" }
        });
        var result = response["result"]!;
        var text = (string)result["content"]![0]!["text"]!;
        Assert.False((bool)result["isError"]!, text);
        return text;
    }

    /// <summary>Sends one request and reads its response; the server answers in arrival order.</summary>
    private static async Task<JsonObject> RequestAsync(Process process, int id, string method, JsonObject parameters)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
        await process.StandardInput.WriteLineAsync(request.ToJsonString());
        await process.StandardInput.FlushAsync();

        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(LoadTimeout);
        Assert.True(line is not null, $"reforge mcp closed stdout before answering request {id}");
        var response = Assert.IsType<JsonObject>(JsonNode.Parse(line!));
        Assert.Equal(id, (int)response["id"]!);
        return response;
    }
}
