using DataDrift.Core;
using System.ComponentModel;

namespace DataDrift.Windows;

// Notifications only schedule verification. No event is treated as file evidence.
public sealed class ChangeMonitor : IDisposable
{
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly object gate = new();
    private DateTimeOffset due = DateTimeOffset.MinValue;
    private DateTimeOffset? dirty;
    private DateTimeOffset quietUntil;
    private DateTimeOffset cooldown;
    private bool failed;
    public bool Degraded { get { lock (gate) return failed; } }

    public void Signal(DateTimeOffset now, bool lost = false)
    {
        lock (gate)
        {
            failed |= lost;
            dirty ??= now;
            quietUntil = now.AddSeconds(3);
        }
    }

    public bool Take(DateTimeOffset now)
    {
        lock (gate)
        {
            if (now < cooldown || (now < due && (dirty is null ||
                now < quietUntil && now < dirty.Value.AddSeconds(30)))) return false;
            dirty = null;
            due = now.AddMinutes(15);
            cooldown = now.AddSeconds(30);
            return true;
        }
    }

    public void Watch(MigrationRecord record, StateStore store)
    {
        Dispose();
        lock (gate) failed = false;
        var probe = new WindowsProbe();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { record.OriginalPath, record.TargetPath })
        {
            try
            {
                probe.ValidateStateBoundary(path, store);
                var parent = Path.GetDirectoryName(path);
                if (parent != null && probe.ResolvedLocalPath(parent) is { } local)
                    Add(local, Path.GetFileName(path), false);
                var endpoint = probe.Inspect(path);
                if (endpoint.Identity is null || endpoint.ResolvedPath is not { } resolved ||
                    endpoint.Kind is not (EndpointKind.Directory or EndpointKind.Junction or EndpointKind.SymbolicLink))
                {
                    lock (gate) failed = true;
                    continue;
                }
                if (roots.Add(resolved)) Add(resolved, "*", true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
            {
                lock (gate) failed = true;
            }
        }
    }

    private void Add(string path, string filter, bool recursive)
    {
        var watcher = new FileSystemWatcher(path, filter) { IncludeSubdirectories = recursive };
        watchers.Add(watcher);
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += Changed;
        watcher.Error += (_, _) => Signal(DateTimeOffset.UtcNow, true);
        watcher.EnableRaisingEvents = true;
    }

    private void Changed(object sender, FileSystemEventArgs e) => Signal(DateTimeOffset.UtcNow);

    public void Dispose()
    {
        foreach (var watcher in watchers) watcher.Dispose();
        watchers.Clear();
    }
}
