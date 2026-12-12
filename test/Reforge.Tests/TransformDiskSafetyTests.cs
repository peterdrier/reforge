using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

namespace Reforge.Tests;

public class TransformDiskSafetyTests
{
    [Fact]
    public async Task AppliedTransformsPreserveRuntimeBehaviorInDebugAndRelease()
    {
        using var box = new DiskSolution("App", "Beta", "Unused");
        box.Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <ItemGroup Condition="'$(Configuration)' == 'Debug'">
                <ProjectReference Include="../Beta/Beta.csproj" />
              </ItemGroup>
              <ItemGroup>
                <ProjectReference Include="../Beta/Beta.csproj" Condition="'$(Configuration)' == 'Release'" />
                <ProjectReference Include="../Unused/Unused.csproj">
                  <!-- Keep until </ProjectReference> example -->
                </ProjectReference>
              </ItemGroup>
            </Project>
            """);
        box.Write("Beta/Beta.csproj", DiskSolution.Library);
        box.Write("Beta/Marker.cs", "namespace Beta; public class Marker { }");
        box.Write("Unused/Unused.csproj", DiskSolution.Library);
        box.Write("App/MoveSource.cs", """
            #define ENABLED
            namespace Demo;
            public static class MoveSource
            {
                public static int Conditional()
                {
            #if ENABLED
                    return 1;
            #else
                    return 2;
            #endif
                }
            }
            """);
        box.Write("App/Program.cs", """
            using System;
            using System.Reflection;

            namespace Other { public interface IShared { } }
            namespace Demo
            {
                using Other;
                public interface IRead { }
                public interface IWide : IRead { }
                public sealed class Wide : IWide { }
                public sealed class Consumer
                {
                    public Consumer(IWide dep) { Console.WriteLine(Pick(dep)); }
                    private static int Pick(IWide dep) => 1;
                    private static int Pick(IRead dep) => 2;
                }
                public readonly struct Token
                {
                    public static implicit operator int(Token _) { Console.WriteLine("converted"); return 0; }
                }
                public sealed class Destination { }
                public sealed class DynamicSample { public int DynamicValue() => 5; }
                public sealed class Product { public int Get() => 3; }
                public sealed class InjectionTarget
                {
                    public InjectionTarget(bool skip)
                    {
                        if (skip) return;
                        Console.WriteLine("body");
                    }
                }
                public static class Run
                {
                    public static void Handle(int unused) { }
                    public static void Main()
                    {
                        _ = new Consumer(new Wide());
                        var token = new Token();
                        Handle(token);
                        Console.WriteLine(MoveSource.Conditional());
                        dynamic sample = new DynamicSample();
                        Console.WriteLine(sample.DynamicValue());
                        Console.WriteLine(typeof(IShared).FullName);
            #if !DEBUG
                        Console.WriteLine(typeof(Beta.Marker).Name);
            #endif
                        var type = typeof(InjectionTarget);
                        var ctor = type.GetConstructors()[0];
                        var dependency = new Wide();
                        foreach (var skip in new[] { true, false })
                        {
                            var injected = ctor.GetParameters().Length == 2;
                            var instance = ctor.Invoke(injected ? new object[] { skip, dependency } : new object[] { skip });
                            var field = type.GetField("_wide", BindingFlags.NonPublic | BindingFlags.Instance);
                            Console.WriteLine(!injected || ReferenceEquals(dependency, field?.GetValue(instance)));
                        }
                    }
                }
            }
            """);

        var debug = await box.RunProgramAsync("Debug");
        var release = await box.RunProgramAsync("Release");
        Assert.Equal("1\nconverted\n1\n5\nOther.IShared\nTrue\nbody\nTrue", debug);
        Assert.Equal("1\nconverted\n1\n5\nOther.IShared\nMarker\nTrue\nbody\nTrue", release);

        var before = new[] { "App/Program.cs", "App/MoveSource.cs", "App/App.csproj" }
            .ToDictionary(file => file, box.ReadBytes);
        await box.RefusesAsync("would bind to", "narrow-interface", "Consumer", "IWide", "--to", "IRead");
        await box.RefusesAsync("side effects", "remove-parameter", "Run.Handle", "unused");
        await box.RefusesAsync("preprocessor directives would change", "move-method", "MoveSource.Conditional", "--to", "Destination");
        await box.RefusesAsync("dynamic invocation", "narrow-visibility", "DynamicSample.DynamicValue", "--to", "private");
        await box.RefusesAsync("would no longer refer", "extract-interface", "Product", "--name", "IShared");
        foreach (var (file, bytes) in before)
            Assert.Equal(bytes, box.ReadBytes(file));
        Assert.False(File.Exists(box.PathOf("App/IShared.cs")));

        await box.AppliesAsync("inject", "InjectionTarget", "IWide", "--field", "_wide", "--param", "wide");
        await box.AppliesAsync("prune-project-ref", "--project", "App");
        var references = XDocument.Load(box.PathOf("App/App.csproj")).Descendants("ProjectReference").ToArray();
        Assert.Equal(2, references.Length);
        Assert.All(references, item => Assert.Equal("../Beta/Beta.csproj", (string?)item.Attribute("Include")));
        Assert.NotNull(references[0].Parent!.Attribute("Condition"));
        Assert.NotNull(references[1].Attribute("Condition"));
        Assert.Equal(debug, await box.RunProgramAsync("Debug"));
        Assert.Equal(release, await box.RunProgramAsync("Release"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteWorkspaceWarnsOnPreviewAndRefusesApply(bool failedEvaluation)
    {
        using var box = new DiskSolution("Good", "Broken");
        box.Write("Good/Good.csproj", DiskSolution.Library);
        box.Write("Good/Good.cs", "public class Good { public int Old() => 1; }");
        if (failedEvaluation)
            box.Write("Broken/Broken.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <PropertyGroup Condition="'unterminated"><Invalid>value</Invalid></PropertyGroup>
                </Project>
                """);
        var restored = await box.DotnetAsync("restore", "Good/Good.csproj", "--disable-build-servers");
        Assert.True(restored.ExitCode == 0, restored.Error + restored.Output);
        var before = box.ReadBytes("Good/Good.cs");

        var preview = await box.ReforgeAsync("rename", "Good.Old", "New");
        Assert.True(preview.ExitCode == 0, preview.Error + preview.Output);
        using var json = JsonDocument.Parse(preview.Output);
        Assert.True(json.RootElement.TryGetProperty("warning", out var warning), preview.Error + preview.Output);
        Assert.Contains("Incomplete solution load", warning.GetString());
        Assert.Equal(1, json.RootElement.GetProperty("filesChanged").GetInt32());
        await box.RefusesAsync("Incomplete solution load", "rename", "Good.Old", "New");
        Assert.Equal(before, box.ReadBytes("Good/Good.cs"));
    }

    [Fact]
    public async Task FilterWithExcludedCaller_WarnsOnPreviewAndRefusesWriteUntilAllProjectsAreLoaded()
    {
        using var box = new DiskSolution("Lib", "App") { SolutionFile = "filters/Core.slnf" };
        box.Write("Lib/Lib.csproj", DiskSolution.Library);
        box.Write("Lib/Api.cs", "public class Api { public int Get(int unused) => 1; }");
        box.Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        box.Write("App/Caller.cs", "public class Caller { public int Run(Api api) => api.Get(5); }");
        box.Write("Both.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Lib", "Lib\Lib.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "App", "App\App.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """);
        box.Write(box.SolutionFile, """{"solution":{"path":"../Both.sln","projects":["Lib/Lib.csproj"]}}""");
        var original = box.ReadBytes("Lib/Api.cs");
        var preview = await box.ReforgeAsync("remove-parameter", "Api.Get", "unused");
        Assert.True(preview.ExitCode == 0, preview.Error + preview.Output);
        using var json = JsonDocument.Parse(preview.Output);
        Assert.Contains("Solution filter excludes 1", json.RootElement.GetProperty("warning").GetString());
        await box.RefusesAsync("Solution filter excludes 1", "remove-parameter", "Api.Get", "unused");
        Assert.Equal(original, box.ReadBytes("Lib/Api.cs"));

        box.Write(box.SolutionFile, """{"solution":{"path":"../Both.sln","projects":["Lib/Lib.csproj","App/App.csproj"]}}""");
        await box.AppliesAsync("remove-parameter", "Api.Get", "unused");
        Assert.Contains("api.Get()", File.ReadAllText(box.PathOf("App/Caller.cs")));
    }

    private sealed class DiskSolution : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("reforge-transform-disk-");
        public string SolutionFile { get; init; } = "Test.slnx";

        internal const string Library = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """;

        public DiskSolution(params string[] projects) =>
            Write("Test.slnx", "<Solution>" + string.Concat(projects.Select(p => $"<Project Path=\"{p}/{p}.csproj\" />")) + "</Solution>");

        public string PathOf(string file) => Path.Combine(_root.FullName, file);
        public byte[] ReadBytes(string file) => File.ReadAllBytes(PathOf(file));

        public void Write(string file, string contents)
        {
            var path = PathOf(file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        public async Task<string> RunProgramAsync(string configuration)
        {
            var build = await DotnetAsync("build", "App/App.csproj", "--configuration", configuration,
                "--disable-build-servers", "-m:1", "-nodeReuse:false", "-p:UseSharedCompilation=false");
            Assert.True(build.ExitCode == 0, build.Error + build.Output);
            var result = await DotnetAsync($"App/bin/{configuration}/net10.0/App.dll");
            Assert.True(result.ExitCode == 0, result.Error + result.Output);
            return result.Output.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        }

        public Task<(int ExitCode, string Output, string Error)> ReforgeAsync(params string[] args) =>
            DotnetAsync([typeof(TransformRunner).Assembly.Location, .. args, "--solution", SolutionFile, "--format", "json"]);

        public async Task RefusesAsync(string reason, params string[] args)
        {
            var result = await ReforgeAsync([.. args, "--apply"]);
            Assert.True(result.ExitCode != 0, result.Error + result.Output);
            using var json = JsonDocument.Parse(result.Output);
            Assert.Contains(reason, json.RootElement.GetProperty("message").GetString());
        }

        public async Task AppliesAsync(params string[] args)
        {
            var result = await ReforgeAsync([.. args, "--apply"]);
            Assert.True(result.ExitCode == 0, result.Error + result.Output);
            using var json = JsonDocument.Parse(result.Output);
            Assert.True(json.RootElement.GetProperty("applied").GetBoolean(), result.Output);
        }

        public async Task<(int ExitCode, string Output, string Error)> DotnetAsync(params string[] args)
        {
            var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = _root.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);
            startInfo.Environment["REFORGE_CONFIGURATION"] = "Debug";
            startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            startInfo.Environment["DOTNET_NOLOGO"] = "1";
            using var process = Process.Start(startInfo)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, error).WaitAsync(timeout.Token);
                return (process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException($"dotnet {string.Join(' ', args)} did not exit and close its output streams.");
            }
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
