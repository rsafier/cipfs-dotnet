namespace Cipfs;

/// <summary>
/// Folder sync with kubo semantics: watch a directory, and on every change
/// add the file's bytes to the node (unixfs), pin the CID, and — when an
/// IPNS name is configured — republish it at the new root. State (last
/// published CID per directory) lives in memory; restarts simply republish.
///
/// Built entirely on the existing FFI surface: Node.AddUnixfs (bytes -> CID),
/// Node.RunCommand("pin","add",cid) and Node.RunCommand("name","publish",…).
/// </summary>
public sealed class FolderSync : IDisposable
{
    private readonly Node _node;
    private readonly Watcher _watcher;
    private readonly string _ipnsName;   // "" = no IPNS publish
    private readonly Dictionary<string, string> _lastCid = [];
    private readonly object _gate = new();
    private volatile bool _disposed;

    /// <summary>Raised after a directory's files are stored (one event per file).</summary>
    public event Action<WatchEvent>? OnEvent;

    /// <param name="node">A started node (offline is fine; pin/name are local).</param>
    /// <param name="ipnsName">
    /// Optional peer id (or /ipns/… key) to republish at the directory root
    /// after each change. Empty disables IPNS publishing.
    /// </param>
    public FolderSync(Node node, string ipnsName = "")
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _ipnsName = ipnsName;
        _watcher = new Watcher(Store) { Debounce = TimeSpan.FromMilliseconds(300) };
        _watcher.OnEvent += Emit;
    }

    /// <summary>Begin syncing one directory (recursive).</summary>
    public FolderSync Sync(string dir)
    {
        _watcher.Watch(dir);
        return this;
    }

    private (string cid, long size) Store(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string cid = _node.AddUnixfs(bytes);
        try { _node.RunCommand("pin", "add", cid); } catch { /* pin is best effort */ }
        lock (_gate) _lastCid[Path.GetDirectoryName(path)!] = cid;
        return (cid, bytes.Length);
    }

    private void Emit(WatchEvent ev)
    {
        if (_disposed) return;
        // After a batch settles for a directory, republish its IPNS name at
        // the newest stored CID (the file events arrive one per file; the
        // last one per directory wins — matches sync.c's freshest-tree rule).
        if (!string.IsNullOrEmpty(_ipnsName) && ev.Change != WatchChange.Removed)
        {
            lock (_gate)
            {
                if (_lastCid.TryGetValue(ev.Root, out string? cid))
                {
                    try { _node.RunCommand("name", "publish", $"/ipfs/{cid}"); }
                    catch { /* IPNS publish is best effort without a daemon */ }
                }
            }
        }
        OnEvent?.Invoke(ev);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Dispose();
    }
}
