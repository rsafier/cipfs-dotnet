namespace Cipfs;

/// <summary>
/// One kubo-shaped watch event: a file appeared/changed/removed under a
/// watched root. Hash is the unixfs CID of the stored bytes (empty for
/// deletions). Serialized like kubo's watch output: {"Name","Hash","Size"}.
/// </summary>
public sealed record WatchEvent(string Root, string Name, string Hash, long Size, WatchChange Change)
{
    /// <summary>kubo-shaped JSON line: {"Name":…,"Hash":…,"Size":…}</summary>
    public string ToKuboJson() =>
        $"{{\"Name\":\"{Name.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"," +
        $"\"Hash\":\"{Hash}\",\"Size\":{Size}}}";
}

public enum WatchChange { Created, Changed, Removed }

/// <summary>
/// Kubo-semantics directory watcher: recursive FileSystemWatcher with a
/// debounce window, optional per-root CID callback, and kubo-shaped event
/// lines. Pure C# over the existing FFI (Node.AddUnixfs stores bytes and
/// returns the CID; the caller decides what to do with it).
/// </summary>
public sealed class Watcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, DateTime> _last = [];   // path -> last event
    private readonly object _gate = new();
    private readonly Func<string, (string cid, long size)>? _store;
    private readonly Timer _debounce;
    private volatile bool _disposed;

    /// <summary>Raised per stored file with the kubo-shaped event.</summary>
    public event Action<WatchEvent>? OnEvent;

    /// <summary>Debounce window: events for one path within this span collapse.</summary>
    public TimeSpan Debounce { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <param name="store">
    /// Optional per-file storage: given an absolute file path, return
    /// (cid, size). When null, events carry Hash="" (observe-only mode).
    /// </param>
    public Watcher(Func<string, (string cid, long size)>? store = null)
    {
        _store = store;
        _debounce = new Timer(Tick, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Start watching one directory (recursive).</summary>
    public Watcher Watch(string dir)
    {
        dir = Path.GetFullPath(dir);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
        var fsw = new FileSystemWatcher(dir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        fsw.Created += (_, e) => Enqueue(dir, e.FullPath, WatchChange.Created);
        fsw.Changed += (_, e) => Enqueue(dir, e.FullPath, WatchChange.Changed);
        fsw.Deleted += (_, e) => Enqueue(dir, e.FullPath, WatchChange.Removed);
        fsw.Renamed += (_, e) => { Enqueue(dir, e.OldFullPath, WatchChange.Removed); Enqueue(dir, e.FullPath, WatchChange.Created); };
        fsw.EnableRaisingEvents = true;
        lock (_gate) _watchers.Add(fsw);
        return this;
    }

    private void Enqueue(string root, string path, WatchChange change)
    {
        if (_disposed) return;
        if (!File.Exists(path))
        {
            if (change == WatchChange.Removed) Push(RootOf(root), path, "", 0, change);
            return;
        }
        lock (_gate) _last[path] = DateTime.UtcNow;
        _debounce.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    private void Tick(object? state)
    {
        List<KeyValuePair<string, DateTime>> due;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            due = _last.Where(kv => now - kv.Value >= Debounce).ToList();
            foreach (var kv in due) _last.Remove(kv.Key);
            _debounce.Change(_last.Count > 0 ? Debounce : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        foreach (var kv in due)
        {
            string path = kv.Key;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) { Push(RootOf(path), path, "", 0, WatchChange.Removed); continue; }
                string cid = "";
                long size = fi.Length;
                if (_store is not null) (cid, size) = _store(path);
                Push(RootOf(path), path, cid, size, WatchChange.Changed);
            }
            catch { /* a file vanished mid-scan: skip */ }
        }
    }

    private static string RootOf(string root) => root;

    private void Push(string root, string path, string cid, long size, WatchChange change)
    {
        var ev = new WatchEvent(root, Path.GetFileName(path), cid, size, change);
        OnEvent?.Invoke(ev);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounce.Dispose();
        foreach (var w in _watchers) { w.EnableRaisingEvents = false; w.Dispose(); }
        _watchers.Clear();
    }
}
