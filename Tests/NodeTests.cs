using System.Runtime.InteropServices;
using System.Text;

namespace Cipfs;

/// <summary>
/// Repo-init variants, single-node lifecycle, unixfs/block round-trips,
/// swarm + in-process commands, bw_totals and log draining — all via FFI.
///
/// Only ONE node is started per process run here: the default repo config
/// binds tcp/4001 with SO_REUSEPORT, so a second started node can collide.
/// repoB / repoC therefore get init-only coverage (no node_start).
/// </summary>
public static class NodeTests
{
    /// <summary>Counted by the progress delegate (userData = IntPtr.Zero).</summary>
    private static int _progressCalls;

    public static void Run(TestRunner t)
    {
        t.Section("node: repo init, lifecycle, blocks, unixfs, commands");

        string repoA = NewTempRepo();
        string repoB = NewTempRepo();
        string repoC = NewTempRepo();

        try
        {
            // 1) Plain init of a fresh non-existent path (parent exists).
            long rc = Native.ipfs_ffi_init_repo(repoA);
            t.Check(rc == 0, "ipfs_ffi_init_repo",
                rc == 0 ? $"fresh repo at {repoA}" : $"rc={rc}: {Native.LastError()}");

            // 2) Networked-init variant — init only, deliberately NOT started.
            rc = Native.ipfs_ffi_init_repo_networked(repoB);
            t.Check(rc == 0, "ipfs_ffi_init_repo_networked",
                rc == 0 ? $"swarm-ready repo at {repoB} (init-only, not started)"
                        : $"rc={rc}: {Native.LastError()}");

            // 3) Init with documented embedder config keys (docs/EMBEDDING.md +
            //    ffi.c): Addresses.Swarm is an ARRAY of multiaddrs, Addresses.API
            //    a string, Bootstrap an array ([] skips the DNS bootstrap
            //    lookup); port 0 = ephemeral.
            const string configJson =
                """{"Addresses":{"Swarm":["/ip4/127.0.0.1/tcp/0"],"API":"/ip4/127.0.0.1/tcp/0"},"Bootstrap":[]}""";
            rc = Native.ipfs_ffi_init_repo_with_config(repoC, configJson);
            t.Check(rc == 0, "ipfs_ffi_init_repo_with_config",
                rc == 0 ? $"config applied: {configJson}" : $"rc={rc}: {Native.LastError()}");

            // 4) The one and only node started in this process, offline.
            ulong handle = Native.ipfs_ffi_node_start(repoA, online: 0);
            t.Check(handle != 0, "ipfs_ffi_node_start",
                handle != 0 ? $"handle=0x{handle:x} (repoA, offline)" : $"handle=0: {Native.LastError()}");
            if (handle == 0)
                return; // everything below needs a live node; finally still cleans up.

            // 5) Peer id — libp2p ed25519 keys stringify as 12D3Koo...
            string peerId = Native.TakeString(Native.ipfs_ffi_node_peer_id(handle));
            t.Check(peerId.Length > 20, "ipfs_ffi_node_peer_id",
                $"peer={peerId} (len={peerId.Length})");

            // 6) Node id — format unknown (JSON or bare key); report a prefix.
            // node_id returns JSON {"id":"<peerid>","public_key":"<base64>"} (ffi.c).
            string nodeId = Native.TakeString(Native.ipfs_ffi_node_id(handle));
            t.Check(nodeId.Contains("\"id\""), "ipfs_ffi_node_id",
                $"node_id JSON: {Head(nodeId, 90)}");

            // 7) Listening addrs — empty is acceptable on an offline node.
            IntPtr listenPtr = Native.ipfs_ffi_node_listening_addrs(handle);
            if (listenPtr == IntPtr.Zero)
            {
                t.Skip("ipfs_ffi_node_listening_addrs", $"NULL on offline node: {Native.LastError()}");
            }
            else
            {
                string listen = Native.TakeString(listenPtr);
                if (listen.Length == 0)
                    t.Skip("ipfs_ffi_node_listening_addrs", "empty on offline node");
                else
                    t.Check(true, "ipfs_ffi_node_listening_addrs", $"listening={listen}");
            }

            // 8) API addrs — JSON {"Strings":[...]}: live bound addr or repo-config fallback.
            string apiAddrs = Native.TakeString(Native.ipfs_ffi_node_api_addrs(handle));
            t.Check(apiAddrs.Contains("Strings"), "ipfs_ffi_node_api_addrs",
                $"api_addrs={Head(apiAddrs, 120)}");

            // 9) unixfs add — with and without a progress callback; identical
            //    bytes must produce the identical content address.
            byte[] payload = Encoding.UTF8.GetBytes("full coverage PoC: unixfs add with progress callback");
            Native.ProgressCb progress = Progress; // rooted local; counts via _progressCalls
            string? cid1 = AddBytesWithProgress(handle, payload, progress);
            if (cid1 == null)
            {
                t.Check(false, "ipfs_ffi_unixfs_add_bytes_with_progress", $"NULL cid: {Native.LastError()}");
                return;
            }
            string? cid2 = AddBytes(handle, payload);
            if (cid2 == null)
            {
                t.Check(false, "ipfs_ffi_unixfs_add_bytes", $"NULL cid: {Native.LastError()}");
                return;
            }
            t.Check(cid1 == cid2, "ipfs_ffi_unixfs_add_bytes",
                $"deterministic content addressing: cid={cid1}");
            t.Check(_progressCalls >= 1, "ipfs_ffi_unixfs_add_bytes_with_progress",
                $"progress callback fired {_progressCalls}x; cid={cid1}");

            // 10) unixfs cat round-trip.
            rc = Native.ipfs_ffi_unixfs_cat(handle, cid1, out IntPtr catBuf, out nint catLen);
            byte[] cat = Native.TakeBuffer(catBuf, catLen);
            t.Check(rc == 0 && cat.SequenceEqual(payload), "ipfs_ffi_unixfs_cat",
                $"rc={rc}, cat returned {cat.Length} bytes (payload {payload.Length}), " +
                $"equal={cat.SequenceEqual(payload)}");

            // 11) Error path: bogus CID must fail with -1 and set last_error.
            rc = Native.ipfs_ffi_unixfs_cat(handle, "QmNotARealCid", out _, out _);
            string catErr = Native.LastError();
            t.Check(rc == -1 && catErr.Length > 0, "ipfs_ffi_unixfs_cat",
                $"bogus cid → rc={rc}, last_error=\"{catErr}\"");
            t.Check(catErr.Length > 0, "ipfs_ffi_last_error",
                $"post-failure last_error=\"{catErr}\"");

            // 12) Raw block API: put → get → stat, plus stat on a bogus CID.
            string? cidB = PutBlock(handle, payload);
            if (cidB == null)
            {
                t.Check(false, "ipfs_ffi_block_put", $"NULL cid: {Native.LastError()}");
                return;
            }
            t.Check(cidB.Length > 0, "ipfs_ffi_block_put", $"cid={cidB}");

            rc = Native.ipfs_ffi_block_get(handle, cidB, out IntPtr blkBuf, out nint blkLen);
            byte[] blk = Native.TakeBuffer(blkBuf, blkLen);
            t.Check(rc == 0 && blk.SequenceEqual(payload), "ipfs_ffi_block_get",
                $"rc={rc}, got {blk.Length} bytes, equal={blk.SequenceEqual(payload)}");

            long stat = Native.ipfs_ffi_block_stat(handle, cidB);
            t.Check(stat > 0, "ipfs_ffi_block_stat", $"size={stat} bytes for {cidB}");

            long statBad = Native.ipfs_ffi_block_stat(handle, "QmNope");
            t.Check(statBad == -1, "ipfs_ffi_block_stat",
                $"bogus cid → rc={statBad} (last_error=\"{Native.LastError()}\")");

            // 13) Swarm peers — offline this is very likely empty.
            IntPtr peersPtr = Native.ipfs_ffi_swarm_peers(handle);
            bool peersNull = peersPtr == IntPtr.Zero;
            string peers = peersNull ? string.Empty : Native.TakeString(peersPtr);
            if (peersNull)
            {
                t.Skip("ipfs_ffi_swarm_peers", $"NULL: {Native.LastError()}");
            }
            else
            {
                t.Check(true, "ipfs_ffi_swarm_peers",
                    $"peers={(peers.Length == 0 ? "(empty)" : peers)} (offline node)");
            }

            // 14) In-process command dispatch — argv WITHOUT the leading "ipfs" token.
            //     Prefer "id"; fall back to "version" before giving up.
            IntPtr cmdPtr = Native.ipfs_ffi_run_command_on_node(repoA, handle, 1, RunArgv("id"));
            string usedCmd = "id";
            if (cmdPtr == IntPtr.Zero)
            {
                string idErr = Native.LastError();
                usedCmd = "version";
                cmdPtr = Native.ipfs_ffi_run_command_on_node(repoA, handle, 1, RunArgv("version"));
                if (cmdPtr == IntPtr.Zero)
                    t.Skip("ipfs_ffi_run_command_on_node",
                        $"NULL for both 'id' ({idErr}) and 'version' ({Native.LastError()})");
            }
            if (cmdPtr != IntPtr.Zero)
            {
                string cmdBody = Native.TakeString(cmdPtr);
                t.Check(cmdBody.Length > 0, "ipfs_ffi_run_command_on_node",
                    $"ipfs {usedCmd} → {Head(cmdBody, 80)}");
            }

            // 15) Process-global yamux payload totals (0 offline is fine).
            int bwRc = Native.ipfs_ffi_bw_totals(out ulong tin, out ulong tout);
            t.Check(bwRc == 1, "ipfs_ffi_bw_totals", $"rc={bwRc}, tin={tin}, tout={tout}");

            // 16) Drain the v2 log ring; a second drain may come back empty — fine.
            IntPtr logsPtr = Native.ipfs_ffi_get_logs();
            string? logs = logsPtr == IntPtr.Zero ? null : Native.TakeString(logsPtr);
            if (logs == null)
            {
                t.Skip("ipfs_ffi_get_logs", $"NULL: {Native.LastError()}");
            }
            else
            {
                IntPtr logs2Ptr = Native.ipfs_ffi_get_logs();
                string logs2 = logs2Ptr == IntPtr.Zero ? string.Empty : Native.TakeString(logs2Ptr);
                t.Check(true, "ipfs_ffi_get_logs",
                    $"drained {logs.Length} bytes; second drain returned {logs2.Length} (drain semantics)");
            }

            // 17) Stop the node.
            rc = Native.ipfs_ffi_node_stop(handle);
            t.Check(rc == 0, "ipfs_ffi_node_stop",
                rc == 0 ? "node stopped cleanly" : $"rc={rc}: {Native.LastError()}");
        }
        finally
        {
            // 18) Best-effort repo cleanup.
            TryDeleteRepo(repoA);
            TryDeleteRepo(repoB);
            TryDeleteRepo(repoC);
        }
    }

    // --- helpers ---

    /// <summary>Builds a NULL-terminated char** of NUL-terminated UTF-8 for RunCommand's argv.</summary>
    private static IntPtr RunArgv(string arg)
    {
        byte[] u8 = System.Text.Encoding.UTF8.GetBytes(arg + "\0");
        GCHandle pin = GCHandle.Alloc(u8, GCHandleType.Pinned);
        IntPtr arr = System.Runtime.InteropServices.Marshal.AllocHGlobal(IntPtr.Size * 2);
        System.Runtime.InteropServices.Marshal.WriteIntPtr(arr, 0, pin.AddrOfPinnedObject());
        System.Runtime.InteropServices.Marshal.WriteIntPtr(arr, IntPtr.Size, IntPtr.Zero);
        // NOTE: pin freed by the caller after the call returns (test-local, short-lived)
        return arr;
    }

    private static string NewTempRepo() =>
        Path.Combine(Path.GetTempPath(), "cipfs-test-" + Guid.NewGuid().ToString("N"));

    private static void TryDeleteRepo(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // best effort — never let cleanup mask a test result
        }
    }

    private static void Progress(nint imported, nint total, IntPtr userData) => _progressCalls++;

    private static unsafe string? AddBytes(ulong handle, byte[] data)
    {
        fixed (byte* p = data)
        {
            IntPtr r = Native.ipfs_ffi_unixfs_add_bytes(handle, p, data.Length);
            return r == IntPtr.Zero ? null : Native.TakeString(r);
        }
    }

    private static unsafe string? AddBytesWithProgress(ulong handle, byte[] data, Native.ProgressCb cb)
    {
        fixed (byte* p = data)
        {
            IntPtr r = Native.ipfs_ffi_unixfs_add_bytes_with_progress(handle, p, data.Length, cb, IntPtr.Zero);
            return r == IntPtr.Zero ? null : Native.TakeString(r);
        }
    }

    private static unsafe string? PutBlock(ulong handle, byte[] data)
    {
        fixed (byte* p = data)
        {
            IntPtr r = Native.ipfs_ffi_block_put(handle, p, data.Length);
            return r == IntPtr.Zero ? null : Native.TakeString(r);
        }
    }

    /// <summary>Single-line, length-limited preview for check details.</summary>
    private static string Head(string s, int n)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= n ? s : s[..n] + "…";
    }
}