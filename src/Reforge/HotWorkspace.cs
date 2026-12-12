using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>Owns the watched workspace and serializes refreshes with command execution.</summary>
internal sealed class HotWorkspace : IAsyncDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private readonly CancellationTokenSource _shutdown;
    private readonly Channel<string> _changes = Channel.CreateUnbounded<string>();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly TextWriter _log;
    private FileSystemWatcher[] _watchers = [];
    private readonly Task _reloadLoop;
    private WorkspaceSnapshot _snapshot;
    private Dictionary<string, FileStamp> _knownFiles;
    private Dictionary<string, FileStamp>? _failedFiles;
    private string? _reloadFailure;
    private long _changeVersion;

    internal WorkspaceIdentity Identity => _snapshot.Identity;

    private HotWorkspace(WorkspaceSnapshot snapshot, TextWriter log, CancellationToken ct)
    {
        _snapshot = snapshot;
        _log = log;
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _knownFiles = CaptureKnownFiles(snapshot);
        try { _watchers = StartWatchers(snapshot); }
        catch
        {
            _shutdown.Dispose();
            throw;
        }
        _reloadLoop = RunReloadLoopAsync(_shutdown.Token);
    }

    internal static async Task<HotWorkspace> OpenAsync(WorkspaceIdentity identity, TextWriter log, CancellationToken ct)
    {
        var snapshot = await WorkspaceHelper.LoadAsync(identity, log, ct);
        try { return new HotWorkspace(snapshot, log, ct); }
        catch
        {
            snapshot.Solution.Workspace.Dispose();
            throw;
        }
    }

    internal sealed class Lease(WorkspaceSnapshot snapshot, SemaphoreSlim gate) : IDisposable
    {
        internal WorkspaceSnapshot Snapshot => snapshot;
        public void Dispose() => gate.Release();
    }

    internal async Task<Lease> AcquireAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await RefreshAsync(ct);
            if (_reloadFailure is not null)
                throw new InvalidOperationException($"Workspace reload failed: {_reloadFailure}");
            return new Lease(_snapshot, _gate);
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    private async Task RunReloadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _changes.Reader.WaitToReadAsync(ct))
            {
                long version;
                do
                {
                    version = Volatile.Read(ref _changeVersion);
                    await Task.Delay(Debounce, ct);
                } while (version != Volatile.Read(ref _changeVersion));

                await _gate.WaitAsync(ct);
                try { await RefreshAsync(ct); }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var paths = new HashSet<string>(WorkspaceIdentity.PathComparer);
        while (_changes.Reader.TryRead(out var path))
            paths.Add(path);

        var observed = _failedFiles ?? _knownFiles;
        var before = new Dictionary<string, FileStamp>(observed, WorkspaceIdentity.PathComparer);
        try
        {
            // Watcher callbacks can arrive after a request sent immediately following a save.
            // Check known files at dispatch, including both the filter and parent manifest.
            foreach (var (file, prior) in observed)
            {
                var stamp = FileStamp.Read(file);
                before[file] = stamp;
                if (prior != stamp)
                    paths.Add(file);
            }

            if (paths.Count == 0) return;
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            var update = _reloadFailure is null
                ? await IncrementalWorkspaceUpdater.ApplyAsync(_snapshot.Solution, paths, ct)
                : IncrementalWorkspaceUpdater.Result.FullReload("previous reload failed");

            if (update.Solution is not null)
            {
                var snapshot = _snapshot.WithSolution(update.Solution);
                Commit(snapshot, ReadUpdatedStamps(snapshot, before), ct);
                if (update.FilesApplied > 0)
                    _log.WriteLine($"Workspace incrementally updated ({update.FilesApplied} file(s)) in {sw.ElapsedMilliseconds}ms");
            }
            else
            {
                _log.WriteLine($"File changes need a full reload ({update.FullReloadReason}); reloading workspace...");
                await ReloadAsync(before, ct);
                _log.WriteLine($"Workspace reloaded in {sw.ElapsedMilliseconds}ms");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var path in paths)
                EnqueueChange(path);
            throw;
        }
        catch (Exception ex)
        {
            // A bad save should not cause every request to repeat the same failed open.
            _failedFiles = before;
            _reloadFailure = ex.Message;
            _log.WriteLine($"Reload failed: {ex.Message}");
        }
    }

    private async Task ReloadAsync(Dictionary<string, FileStamp> before, CancellationToken ct)
    {
        var loaded = await WorkspaceHelper.LoadAsync(Identity, _log, ct);
        FileSystemWatcher[]? watchers = null;
        try
        {
            var stamps = ReadUpdatedStamps(loaded, before);
            // Also notice a repair to a newly listed project, even outside our current watch roots.
            foreach (var (file, stamp) in stamps)
                before.TryAdd(file, stamp);

            var health = BuildInspector.InspectLoad(loaded.Solution);
            var previous = BuildInspector.InspectLoad(_snapshot.Solution);
            var newFailure = health.Messages.Except(previous.Messages, StringComparer.Ordinal).FirstOrDefault();
            var newMissing = MissingProjects(loaded)
                .Except(MissingProjects(_snapshot), WorkspaceIdentity.PathComparer).FirstOrDefault();
            if (newFailure is not null || newMissing is not null)
                throw new InvalidOperationException(newFailure
                    ?? $"A listed C# project could not be loaded: {newMissing}");

            watchers = StartWatchers(loaded);
            var oldSnapshot = _snapshot;
            var oldWatchers = _watchers;
            Commit(loaded, stamps, ct);
            _watchers = watchers;
            watchers = null;
            foreach (var watcher in oldWatchers)
                watcher.Dispose();
            oldSnapshot.Solution.Workspace.Dispose();
        }
        finally
        {
            if (watchers is not null)
                foreach (var watcher in watchers)
                    watcher.Dispose();
            if (!ReferenceEquals(_snapshot, loaded))
                loaded.Solution.Workspace.Dispose();
        }
    }

    private void Commit(WorkspaceSnapshot snapshot, Dictionary<string, FileStamp> stamps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _snapshot = snapshot;
        _knownFiles = stamps;
        _failedFiles = null;
        _reloadFailure = null;
    }

    private static IEnumerable<string> MissingProjects(WorkspaceSnapshot snapshot) =>
        snapshot.ListedProjects.IsDefault
            ? []
            : snapshot.ListedProjects.Except(
                snapshot.Solution.Projects.Select(project => project.FilePath).OfType<string>().Select(Path.GetFullPath),
                WorkspaceIdentity.PathComparer);

    // Keep stamps measured before the refresh so that changes during it remain detectable.
    private static Dictionary<string, FileStamp> ReadUpdatedStamps(
        WorkspaceSnapshot snapshot, Dictionary<string, FileStamp> before)
        => KnownFiles(snapshot).Distinct(WorkspaceIdentity.PathComparer).ToDictionary(
            file => file, file => before.TryGetValue(file, out var stamp) ? stamp : FileStamp.Read(file),
            WorkspaceIdentity.PathComparer);

    private readonly record struct FileStamp(long Length, DateTime WriteTime, DateTime CreationTime)
    {
        internal static FileStamp Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc) : default;
        }
    }

    private static Dictionary<string, FileStamp> CaptureKnownFiles(WorkspaceSnapshot snapshot)
        => KnownFiles(snapshot).Distinct(WorkspaceIdentity.PathComparer)
            .ToDictionary(path => path, FileStamp.Read, WorkspaceIdentity.PathComparer);

    private static IEnumerable<string> KnownFiles(WorkspaceSnapshot snapshot)
    {
        yield return snapshot.Identity.Path;
        if (snapshot.Solution.FilePath is { } parent)
            yield return parent;
        foreach (var path in ProjectPaths(snapshot).Distinct(WorkspaceIdentity.PathComparer))
        {
            yield return path;
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir is not null; dir = dir.Parent)
                foreach (var name in IncrementalWorkspaceUpdater.BuildInputNames)
                    yield return Path.Combine(dir.FullName, name);
        }

        foreach (var document in snapshot.Solution.Projects.SelectMany(project => project.Documents))
            if (document.FilePath is { } file && Path.IsPathFullyQualified(file))
                yield return file;
    }

    private static IEnumerable<string> ProjectPaths(WorkspaceSnapshot snapshot) =>
        snapshot.Solution.Projects.Select(project => project.FilePath).OfType<string>()
            .Concat(snapshot.ListedProjects.IsDefault ? [] : snapshot.ListedProjects);

    private FileSystemWatcher[] StartWatchers(WorkspaceSnapshot snapshot)
    {
        var directories = ProjectPaths(snapshot)
            .Append(snapshot.Identity.Path).Append(snapshot.Solution.FilePath)
            .OfType<string>().Select(path => Path.GetDirectoryName(path)!)
            .Where(Directory.Exists).Distinct(WorkspaceIdentity.PathComparer)
            .OrderBy(dir => dir.Length);
        var roots = new List<string>();
        foreach (var directory in directories)
            if (!roots.Any(root => IsUnder(root, directory)))
                roots.Add(directory);

        var watchers = new List<FileSystemWatcher>();
        try
        {
            foreach (var root in roots)
            {
                var files = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                    InternalBufferSize = 64 * 1024
                };
                watchers.Add(files);
                foreach (var filter in IncrementalWorkspaceUpdater.BuildInputNames.Concat(["*.cs", "*.csproj", "*.sln", "*.slnx", "*.slnf"]))
                    files.Filters.Add(filter);
                var folders = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName,
                    InternalBufferSize = 64 * 1024
                };
                watchers.Add(folders);
                AttachWatcher(files, root);
                AttachWatcher(folders, root);
            }
            return watchers.ToArray();
        }
        catch
        {
            foreach (var watcher in watchers)
                watcher.Dispose();
            throw;
        }
    }

    private static bool IsUnder(string root, string directory)
    {
        var relative = Path.GetRelativePath(root, directory);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private void AttachWatcher(FileSystemWatcher watcher, string root)
    {
        void Enqueue(string path)
        {
            if (!IncrementalWorkspaceUpdater.IsIgnored(root, path))
                EnqueueChange(path);
        }

        watcher.Changed += (_, e) => Enqueue(e.FullPath);
        watcher.Created += (_, e) => Enqueue(e.FullPath);
        watcher.Deleted += (_, e) => Enqueue(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            Enqueue(e.OldFullPath);
            Enqueue(e.FullPath);
        };
        watcher.Error += (_, e) =>
        {
            _log.WriteLine($"File watcher error ({e.GetException().Message}); scheduling a full reload.");
            EnqueueChange(Identity.Path);
        };
        watcher.EnableRaisingEvents = true;
    }

    private void EnqueueChange(string path)
    {
        Interlocked.Increment(ref _changeVersion);
        _changes.Writer.TryWrite(path);
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _changes.Writer.TryComplete();
        await _reloadLoop;
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _snapshot.Solution.Workspace.Dispose();
        _gate.Dispose();
        _shutdown.Dispose();
    }
}
