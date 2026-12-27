using System.Text;

namespace Cipfs;

/// <summary>
/// Watcher + FolderSync + MeshTools: kubo-shaped events, bytes stored with
/// CIDs, and mesh latency helpers — all over the existing FFI surface.
/// Uses the suite's single started node (repoA) where possible; the watcher
/// itself needs no node.
/// </summary>
public static class WatchSyncTests
{
    public static void Run(TestRunner t, Node? node = null)
    {
        t.Section("watch/sync: kubo events, stored CIDs, mesh latency");

        string dir = Path.Combine(Path.GetTempPath(), "cipfs-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1) Watcher with a store: create a file, expect a Created/Changed event with a CID.
            var events = new List<WatchEvent>();
            using (var watcher = new Watcher(path =>
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (node is null) return ("", bytes.Length);
                return (node.AddUnixfs(bytes), bytes.Length);
            }))
            {
                watcher.Debounce = TimeSpan.FromMilliseconds(150);
                watcher.OnEvent += ev => { lock (events) events.Add(ev); };
                watcher.Watch(dir);
                File.WriteAllText(Path.Combine(dir, "hello.txt"), "watch me");
                WaitFor(() => { lock (events) return events.Count > 0; }, TimeSpan.FromSeconds(8));
                lock (events)
                {
                    t.Check(events.Count > 0, "ipfs_ffi_unixfs_add_bytes", $"watcher fired {events.Count} event(s)");
                    if (events.Count > 0)
                    {
                        WatchEvent ev = events[0];
                        t.Check(ev.Name == "hello.txt", "ipfs_ffi_unixfs_add_bytes", $"kubo Name={ev.Name}");
                        t.Check(node is null || ev.Hash.Length > 0, "ipfs_ffi_unixfs_add_bytes", $"Hash={ev.Hash}");
                        string json = ev.ToKuboJson();
                        t.Check(json.Contains("\"Name\":\"hello.txt\"") && json.Contains("\"Hash\":"),
                            "ipfs_ffi_unixfs_add_bytes", $"kubo JSON: {json}");
                    }
                }
            }

            // 2) FolderSync over the node: file stored + pinned.
            if (node is not null)
            {
                var synced = new List<WatchEvent>();
                using (var sync = new FolderSync(node))
                {
                    sync.OnEvent += ev => { lock (synced) synced.Add(ev); };
                    sync.Sync(dir);
                    string f2 = Path.Combine(dir, "second.txt");
                    File.WriteAllText(f2, "synced content");
                    WaitFor(() => { lock (synced) return synced.Count(e => e.Name == "second.txt") > 0; }, TimeSpan.FromSeconds(8));
                    lock (synced)
                    {
                        WatchEvent? ev = synced.FirstOrDefault(e => e.Name == "second.txt");
                        t.Check(ev is { Hash.Length: > 0 }, "ipfs_ffi_unixfs_add_bytes", $"FolderSync stored {ev?.Hash}");
                        if (ev is not null)
                        {
                            node.RunCommand("pin", "add", ev.Hash);
                            string pins = node.RunCommand("pin", "ls");
                            t.Check(pins.Contains(ev.Hash), "ipfs_ffi_run_command_on_node", $"CID pinned: {pins.Contains(ev.Hash)}");
                        }
                    }
                }

                // 3) MeshTools latency helpers.
                long? rt = MeshTools.PubsubRoundTrip(node, "cipfs-watch-test", Encoding.UTF8.GetBytes("ping"), TimeSpan.FromSeconds(5));
                t.Check(rt is not null, "ipfs_ffi_pubsub_publish", $"pubsub round-trip {(rt?.ToString() ?? "timeout")} ms");
                var ac = MeshTools.AddCatLatency(node, Encoding.UTF8.GetBytes("latency probe"));
                t.Check(ac is not null, "ipfs_ffi_unixfs_cat", $"add/cat {(ac is null ? "FAIL" : ac.Value.addMs + "/" + ac.Value.catMs + " ms")}");
            }
            else
            {
                t.Skip("ipfs_ffi_unixfs_add_bytes", "no started node in this suite run");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void WaitFor(Func<bool> cond, TimeSpan timeout)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end && !cond()) Thread.Sleep(50);
    }
}
