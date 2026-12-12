using System.Security.Cryptography;
using System.Text;

namespace Reforge;

internal sealed record WorkspaceIdentity(string Path, string Configuration)
{
    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static WorkspaceIdentity Resolve(string? path, string? workingDirectory = null)
    {
        workingDirectory ??= Directory.GetCurrentDirectory();
        var fullPath = path is null ? FindSolutionFile(workingDirectory) : System.IO.Path.GetFullPath(path, workingDirectory);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Solution file does not exist: {fullPath}", fullPath);
        return new(fullPath, Environment.GetEnvironmentVariable("REFORGE_CONFIGURATION") ?? "");
    }

    internal bool Matches(WorkspaceIdentity? other) => other is not null &&
        PathComparer.Equals(Path, other.Path) && StringComparer.Ordinal.Equals(Configuration, other.Configuration);

    internal string EndpointKey()
    {
        var path = OperatingSystem.IsWindows() ? Path.ToUpperInvariant() : Path;
        var bytes = Encoding.UTF8.GetBytes(path + '\0' + Configuration);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string FindSolutionFile(string workingDirectory)
    {
        for (var dir = new DirectoryInfo(workingDirectory); dir is not null; dir = dir.Parent)
        {
            foreach (var extension in new[] { ".slnx", ".sln" })
            {
                var candidates = dir.GetFiles("*" + extension);
                if (candidates.Length == 1)
                    return candidates[0].FullName;
                if (candidates.Length > 1)
                    throw new InvalidOperationException(
                        $"Multiple {extension} files found in {dir.FullName}. Specify one with --solution:" +
                        Environment.NewLine + string.Join(Environment.NewLine, candidates.Select(f => f.FullName)));
            }
        }

        throw new InvalidOperationException(
            "No .slnx or .sln file found in the current directory or any parent directory. Specify one with --solution.");
    }
}
