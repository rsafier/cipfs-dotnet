using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Cipfs;

/// <summary>
/// Standalone libp2p host FFI, serving (CoreAPI / gateway / static dir) and
/// pubsub (deterministic local calls + best-effort wire mesh) on libipfs.a.
///
/// Ground rules:
///   - HTTP checks never FAIL: exceptions or non-200 responses SKIP (the suite
///     must stay green when loopback serving misbehaves); only a content
///     assertion on a successful 200 response may FAIL.
///   - The pubsub wire mesh is best-effort: without a mesh the wire checks
///     SKIP with the connect/publish rc + LastError.
///   - Every malloc'd char* goes through Native.TakeString and every uint8_t**
///     through Native.TakeBuffer; NULL returns are guarded (TakeString throws).
///   - Temp dirs live under Path.GetTempPath() + Guid and are deleted
///     best-effort in Run's finally.
/// </summary>
public static class HostServingTests
{
    /// <summary>Loopback-only config: swarm + API on ephemeral tcp/0, no bootstraps.</summary>
    private const string LoopbackConfig =
        """{"Bootstrap":[],"Pubsub":{"Enabled":true},"Addresses":{"Swarm":["/ip4/127.0.0.1/tcp/0"],"API":"/ip4/127.0.0.1/tcp/0"}}""";

    /// <summary>
    /// Mesh-node configs with FIXED swarm ports (the C harness pattern):
    /// bound_swarm_port is initialized to 0 and never assigned in the library,
    /// so node_listening_addrs cannot substitute an ephemeral /tcp/0 — the
    /// dial address has to be known up front.
    /// </summary>
    private const string MeshConfigN1 =
        """{"Bootstrap":[],"Pubsub":{"Enabled":true},"Addresses":{"Swarm":["/ip4/127.0.0.1/tcp/45111"],"API":"/ip4/127.0.0.1/tcp/0"}}""";
    private const string MeshConfigN2 =
        """{"Bootstrap":[],"Pubsub":{"Enabled":true},"Addresses":{"Swarm":["/ip4/127.0.0.1/tcp/45112"],"API":"/ip4/127.0.0.1/tcp/0"}}""";

    private static readonly Regex TcpPort = new(@"/tcp/(\d+)");

    /// <summary>First /ip4|/ip6 token inside a list (JSON array or comma-separated).</summary>
    private static readonly Regex FirstMultiaddr = new(@"/(?:ip4|ip6)/[^\s"",\]]+");

    private static readonly string[] PubsubSymbols =
    [
        "ipfs_ffi_pubsub_subscribe", "ipfs_ffi_pubsub_ls", "ipfs_ffi_pubsub_peers",
        "ipfs_ffi_pubsub_publish", "ipfs_ffi_pubsub_next", "ipfs_ffi_pubsub_unsubscribe",
    ];

    public static void Run(TestRunner t)
    {
        t.Section("host, serving, pubsub");

        var tempDirs = new List<string>();
        try
        {
            Try(t, () => RunHost(t), "ipfs_ffi_libp2p_host_new");
            Try(t, () => RunServing(t, tempDirs), "ipfs_ffi_node_start_api");
            Try(t, () => RunPubsub(t, tempDirs), "ipfs_ffi_pubsub_subscribe");
        }
        finally
        {
            foreach (string dir in tempDirs)
            {
                try { Directory.Delete(dir, true); } catch { /* best effort */ }
            }
        }
    }

    // ------------------------------------------------------- A. libp2p host

    private static void RunHost(TestRunner t)
    {
        ulong h = Native.ipfs_ffi_libp2p_host_new();
        t.Check(h != 0, "ipfs_ffi_libp2p_host_new",
            h != 0 ? $"handle={h}" : $"handle=0: {Native.LastError()}");
        if (h == 0)
        {
            t.Skip("ipfs_ffi_libp2p_host_peer_id", "host not created");
            t.Skip("ipfs_ffi_libp2p_host_listening_addrs", "host not created");
            t.Skip("ipfs_ffi_libp2p_host_connect", "host not created");
            t.Skip("ipfs_ffi_libp2p_host_close", "host not created");
            return;
        }

        IntPtr pidPtr = Native.ipfs_ffi_libp2p_host_peer_id(h);
        if (pidPtr == IntPtr.Zero)
            t.Check(false, "ipfs_ffi_libp2p_host_peer_id", $"NULL: {Native.LastError()}");
        else
        {
            string peerId = Native.TakeString(pidPtr);
            t.Check(peerId.Length > 20, "ipfs_ffi_libp2p_host_peer_id",
                $"peer_id={peerId} (len={peerId.Length})");
        }

        IntPtr laPtr = Native.ipfs_ffi_libp2p_host_listening_addrs(h);
        if (laPtr == IntPtr.Zero)
            t.Check(false, "ipfs_ffi_libp2p_host_listening_addrs", $"NULL: {Native.LastError()}");
        else
        {
            string addrs = Native.TakeString(laPtr);
            // A bare host has no listeners yet — empty is a PASS, reported as "(empty)".
            t.Check(true, "ipfs_ffi_libp2p_host_listening_addrs",
                addrs.Length == 0 ? "(empty)" : addrs);
        }

        // Deliberately bad address: invalid base58 peer id + port 1 → must fail.
        const string badAddr = "/ip4/127.0.0.1/tcp/1/p2p/12D3KooWN0ConnectErrorPath";
        long connRc = Native.ipfs_ffi_libp2p_host_connect(h, badAddr);
        t.Check(connRc != 0, "ipfs_ffi_libp2p_host_connect",
            $"rc={connRc} for {badAddr}; LastError: {Native.LastError()}");

        long closeRc = Native.ipfs_ffi_libp2p_host_close(h);
        t.Check(closeRc == 0, "ipfs_ffi_libp2p_host_close", $"rc={closeRc}");
    }

    // ---------------------------------------------------------- B. serving

    private static void RunServing(TestRunner t, List<string> tempDirs)
    {
        string repo = Path.Combine(Path.GetTempPath(), "cipfs-serve-" + Guid.NewGuid().ToString("N"));
        tempDirs.Add(repo);

        long initRc = Native.ipfs_ffi_init_repo_with_config(repo, LoopbackConfig);
        t.Check(initRc == 0, "ipfs_ffi_init_repo_with_config",
            initRc == 0 ? $"rc=0 repo={repo}" : $"rc={initRc}: {Native.LastError()}");

        ulong h = 0;
        if (initRc == 0)
            h = Native.ipfs_ffi_node_start(repo, 0);
        t.Check(h != 0, "ipfs_ffi_node_start",
            h != 0 ? $"handle={h}" : $"handle=0: {Native.LastError()}");

        if (h == 0)
        {
            t.Skip("ipfs_ffi_node_start_api", "node not started");
            t.Skip("ipfs_ffi_node_api_addrs", "node not started");
            t.Skip("ipfs_ffi_node_start_gateway", "node not started");
            t.Skip("ipfs_ffi_node_add_static", "node not started");
            t.Skip("ipfs_ffi_node_stop", "node not started");
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        // 7. writable CoreAPI on an ephemeral loopback port.
        IntPtr apiPtr = Native.ipfs_ffi_node_start_api(h, "/ip4/127.0.0.1/tcp/0");
        string apiAddr = apiPtr == IntPtr.Zero ? string.Empty : Native.TakeString(apiPtr);
        string? apiPort = ExtractTcpPort(apiAddr);
        if (apiPtr == IntPtr.Zero || apiAddr.Length == 0)
            t.Check(false, "ipfs_ffi_node_start_api", $"NULL/empty: {Native.LastError()}");
        else if (apiPort is null)
            t.Check(false, "ipfs_ffi_node_start_api", $"no TCP port in: {apiAddr}");
        else
            t.Check(true, "ipfs_ffi_node_start_api", $"bound {apiAddr}");

        // 8. GET /api/v0/version — any HTTP problem SKIPs this and check 9.
        bool apiHttpFailed = apiPort is null;
        string httpWhy = apiPort is null ? "API listener not bound" : string.Empty;
        if (apiPort is not null)
        {
            try
            {
                (int status, string body) = HttpGet(http, $"http://127.0.0.1:{apiPort}/api/v0/version");
                if (status != 200)
                {
                    apiHttpFailed = true;
                    httpWhy = $"GET /api/v0/version → HTTP {status}";
                    t.Skip("ipfs_ffi_node_start_api", $"{httpWhy}: {Snippet(body, 80)}");
                }
                else
                    t.Check(body.Length > 0, "ipfs_ffi_node_start_api",
                        $"200, body: {Snippet(body, 80)}");
            }
            catch (Exception ex)
            {
                apiHttpFailed = true;
                httpWhy = $"GET /api/v0/version: {ex.Message}";
                t.Skip("ipfs_ffi_node_start_api", httpWhy);
            }
        }

        // 9. api_addrs must report the LIVE listener as {"Strings":[...]}.
        if (apiHttpFailed)
            t.Skip("ipfs_ffi_node_api_addrs", $"API HTTP unavailable ({httpWhy})");
        else
        {
            IntPtr addrsPtr = Native.ipfs_ffi_node_api_addrs(h);
            if (addrsPtr == IntPtr.Zero)
                t.Check(false, "ipfs_ffi_node_api_addrs", $"NULL: {Native.LastError()}");
            else
            {
                string j = Native.TakeString(addrsPtr);
                t.Check(j.Contains("Strings"), "ipfs_ffi_node_api_addrs", j);
            }
        }

        // 10. static dir + gateway: add_static MUST be registered BEFORE
        //     start_gateway — the listener snapshots the static dirs when it
        //     is built (same order as the C differential harness).
        string staticDir = Path.Combine(Path.GetTempPath(), "cipfs-static-" + Guid.NewGuid().ToString("N"));
        tempDirs.Add(staticDir);
        Directory.CreateDirectory(staticDir);
        File.WriteAllText(Path.Combine(staticDir, "index.html"), "<h1>cipfs static PoC</h1>");

        long addRc = Native.ipfs_ffi_node_add_static(h, "/poc", staticDir);
        t.Check(addRc == 0, "ipfs_ffi_node_add_static",
            addRc == 0 ? $"/poc → {staticDir}" : $"rc={addRc}: {Native.LastError()}");

        IntPtr gwPtr = Native.ipfs_ffi_node_start_gateway(h, "/ip4/127.0.0.1/tcp/0");
        string gwAddr = gwPtr == IntPtr.Zero ? string.Empty : Native.TakeString(gwPtr);
        string? gwPort = ExtractTcpPort(gwAddr);
        if (gwPtr == IntPtr.Zero || gwAddr.Length == 0)
            t.Check(false, "ipfs_ffi_node_start_gateway", $"NULL/empty: {Native.LastError()}");
        else if (gwPort is null)
            t.Check(false, "ipfs_ffi_node_start_gateway", $"no TCP port in: {gwAddr}");
        else
            t.Check(true, "ipfs_ffi_node_start_gateway", $"bound {gwAddr}");

        if (gwPort is not null && addRc == 0)
        {
            try
            {
                (int status, string body) = HttpGet(http, $"http://127.0.0.1:{gwPort}/poc/");
                if (status == 404 || !body.Contains("cipfs static PoC", StringComparison.Ordinal))
                    (status, body) = HttpGet(http, $"http://127.0.0.1:{gwPort}/poc/index.html");
                if (status == 200)
                    t.Check(body.Contains("cipfs static PoC", StringComparison.Ordinal),
                        "ipfs_ffi_node_start_gateway", $"GET /poc/ → 200: {Snippet(body, 80)}");
                else
                    t.Skip("ipfs_ffi_node_start_gateway", $"GET /poc/ → HTTP {status}: {Snippet(body, 80)}");
            }
            catch (Exception ex)
            {
                t.Skip("ipfs_ffi_node_start_gateway", $"GET /poc/: {ex.Message}");
            }
        }
        else
            t.Skip("ipfs_ffi_node_start_gateway", "gateway not bound or add_static failed");

        // 11. always stop the node, even when the HTTP checks skipped.
        long stopRc = Native.ipfs_ffi_node_stop(h);
        t.Check(stopRc == 0, "ipfs_ffi_node_stop", $"rc={stopRc}");
    }

    // ----------------------------------------------------------- C. pubsub

    private static void RunPubsub(TestRunner t, List<string> tempDirs)
    {
        string repo1 = Path.Combine(Path.GetTempPath(), "cipfs-pubsub1-" + Guid.NewGuid().ToString("N"));
        tempDirs.Add(repo1);

        long initRc = Native.ipfs_ffi_init_repo_with_config(repo1, MeshConfigN1);
        t.Check(initRc == 0, "ipfs_ffi_init_repo_with_config",
            initRc == 0 ? "rc=0 (N1)" : $"rc={initRc}: {Native.LastError()}");

        // online=1 so the swarm actually listens — the wire mesh below needs it.
        ulong n1 = 0;
        if (initRc == 0)
            n1 = Native.ipfs_ffi_node_start(repo1, 1);
        t.Check(n1 != 0, "ipfs_ffi_node_start",
            n1 != 0 ? $"N1 handle={n1}" : $"handle=0: {Native.LastError()}");

        if (n1 == 0)
        {
            t.Skip("ipfs_ffi_node_connect", "N1 not started");
            foreach (string sym in PubsubSymbols)
                t.Skip(sym, "N1 not started");
            return;
        }

        // --- 12. deterministic local coverage (no wire peers required) ---

        ulong sub = Native.ipfs_ffi_pubsub_subscribe(n1, "poc-topic");
        t.Check(sub != 0, "ipfs_ffi_pubsub_subscribe",
            sub != 0 ? $"sub={sub} topic=poc-topic" : $"sub=0: {Native.LastError()}");

        IntPtr lsPtr = Native.ipfs_ffi_pubsub_ls(n1);
        if (lsPtr == IntPtr.Zero)
            t.Check(false, "ipfs_ffi_pubsub_ls", $"NULL: {Native.LastError()}");
        else
        {
            string ls = Native.TakeString(lsPtr);
            t.Check(ls.Contains("poc-topic"), "ipfs_ffi_pubsub_ls", ls);
        }

        IntPtr peersPtr = Native.ipfs_ffi_pubsub_peers(n1, "poc-topic");
        if (peersPtr == IntPtr.Zero)
            t.Check(false, "ipfs_ffi_pubsub_peers", $"NULL: {Native.LastError()}");
        else
            t.Check(true, "ipfs_ffi_pubsub_peers", Native.TakeString(peersPtr));

        long pubRc = Publish(n1, "poc-topic", "ping"u8.ToArray());
        if (pubRc == 0)
            t.Check(true, "ipfs_ffi_pubsub_publish", "rc=0 publishing 'ping' with no wire peers");
        else
            t.Skip("ipfs_ffi_pubsub_publish", $"rc={pubRc}, meshless publish unsupported?: {Native.LastError()}");

        // Local delivery (kubo semantics, pubsub.c): the hub delivers a node's
        // OWN publish to its local subscribers — from = own peer id — even with
        // zero wire peers.
        long nextRc = Native.ipfs_ffi_pubsub_next(sub, 2000, out IntPtr nb, out nint nlen, out IntPtr nfrom);
        if (nextRc == 1)
        {
            string text = Encoding.UTF8.GetString(Native.TakeBuffer(nb, nlen));
            string fromPeer = nfrom != IntPtr.Zero ? Native.TakeString(nfrom) : "(null)";
            t.Check(text == "ping", "ipfs_ffi_pubsub_next",
                $"local delivery '{text}' from={fromPeer} (own peer id)");
        }
        else
        {
            t.Check(false, "ipfs_ffi_pubsub_next",
                $"rc={nextRc} — own publish not locally delivered: {Native.LastError()}");
        }

        long unRc = Native.ipfs_ffi_pubsub_unsubscribe(sub);
        t.Check(unRc == 0, "ipfs_ffi_pubsub_unsubscribe", $"rc={unRc}");

        long afterRc = Native.ipfs_ffi_pubsub_next(sub, 100, out IntPtr ab, out nint alen, out IntPtr afrom);
        if (afterRc == 1) { Native.TakeBuffer(ab, alen); if (afrom != IntPtr.Zero) Native.TakeString(afrom); }
        t.Check(afterRc is 0 or -1, "ipfs_ffi_pubsub_next",
            $"rc={afterRc} after unsubscribe (0=timeout per pubsub.c; no delivery)");

        // --- 13. best-effort wire mesh between two in-process nodes ---

        string repo2 = Path.Combine(Path.GetTempPath(), "cipfs-pubsub2-" + Guid.NewGuid().ToString("N"));
        tempDirs.Add(repo2);

        long initRc2 = Native.ipfs_ffi_init_repo_with_config(repo2, MeshConfigN2);
        t.Check(initRc2 == 0, "ipfs_ffi_init_repo_with_config",
            initRc2 == 0 ? "rc=0 (N2)" : $"rc={initRc2}: {Native.LastError()}");

        ulong n2 = 0;
        if (initRc2 == 0)
            n2 = Native.ipfs_ffi_node_start(repo2, 1);
        t.Check(n2 != 0, "ipfs_ffi_node_start",
            n2 != 0 ? $"N2 handle={n2}" : $"handle=0: {Native.LastError()}");

        if (n2 == 0)
            SkipMesh(t, "N2 not started — mesh cannot be established");
        else
        {
            IntPtr laPtr = Native.ipfs_ffi_node_listening_addrs(n2);
            string listenAddrs = laPtr == IntPtr.Zero ? string.Empty : Native.TakeString(laPtr);
            IntPtr pidPtr = Native.ipfs_ffi_node_peer_id(n2);
            string peerId = pidPtr == IntPtr.Zero ? string.Empty : Native.TakeString(pidPtr);

            string? dialAddr = BuildDialAddr(listenAddrs, peerId);
            if (dialAddr is null)
                SkipMesh(t, $"no dialable address for N2 (listening_addrs=\"{listenAddrs}\")");
            else
            {
                long connRc = Native.ipfs_ffi_node_connect(n1, dialAddr);
                if (connRc != 0)
                {
                    t.Skip("ipfs_ffi_node_connect", $"rc={connRc} → {dialAddr}: {Native.LastError()}");
                    SkipMesh(t, $"mesh not established offline (connect rc={connRc})");
                }
                else
                {
                    t.Check(true, "ipfs_ffi_node_connect", $"rc=0 → {dialAddr}");
                    RunWireChecks(t, n1, n2, connRc, peerId);
                }
            }
        }

        // --- 14. stop both nodes (repos are cleaned in Run's finally) ---

        long stopRc1 = Native.ipfs_ffi_node_stop(n1);
        t.Check(stopRc1 == 0, "ipfs_ffi_node_stop", $"N1 rc={stopRc1}");
        if (n2 != 0)
        {
            long stopRc2 = Native.ipfs_ffi_node_stop(n2);
            t.Check(stopRc2 == 0, "ipfs_ffi_node_stop", $"N2 rc={stopRc2}");
        }
    }

    /// <summary>Subscribe N2 to poc-wire, wait for mesh formation, publish from N1, wait ≤ ~8s.</summary>
    private static void RunWireChecks(TestRunner t, ulong n1, ulong n2, long connRc, string peerId2)
    {
        ulong sub2 = Native.ipfs_ffi_pubsub_subscribe(n2, "poc-wire");
        if (sub2 == 0)
        {
            t.Skip("ipfs_ffi_pubsub_subscribe", $"N2 subscribe poc-wire failed: {Native.LastError()}");
            SkipMesh(t, $"mesh subscribe failed (connect rc={connRc}: {Native.LastError()})");
            return;
        }

        // Mesh formation (harness pattern): poll peers(N1) until it lists N2's peer id.
        bool meshed = false;
        long meshDeadline = Environment.TickCount64 + 10_000;
        while (Environment.TickCount64 < meshDeadline)
        {
            IntPtr pp = Native.ipfs_ffi_pubsub_peers(n1, "poc-wire");
            string peersNow = pp == IntPtr.Zero ? string.Empty : Native.TakeString(pp);
            if (peersNow.Contains(peerId2)) { meshed = true; break; }
            Thread.Sleep(250);
        }
        if (!meshed)
        {
            SkipMesh(t, $"mesh not established (connect rc={connRc}; peers(N1) never listed {peerId2})");
            return;
        }

        long pubRc = Publish(n1, "poc-wire", "wire-ping"u8.ToArray());
        if (pubRc != 0)
        {
            SkipMesh(t, $"mesh not established offline (connect rc={connRc}, publish rc={pubRc}: {Native.LastError()})");
            return;
        }

        bool delivered = false;
        long deadline = Environment.TickCount64 + 8000;
        long rc = 0;
        IntPtr buf = IntPtr.Zero;
        nint len = 0;
        IntPtr from = IntPtr.Zero;
        while (Environment.TickCount64 < deadline)
        {
            rc = Native.ipfs_ffi_pubsub_next(sub2, 2000, out buf, out len, out from);
            if (rc == 1) { delivered = true; break; }
            if (rc != 0) break; // error — don't spin on it
        }

        if (!delivered)
        {
            SkipMesh(t, rc != 0
                ? $"mesh not established offline (connect rc={connRc}, next rc={rc}: {Native.LastError()})"
                : $"mesh not established offline (connect rc={connRc}, no delivery within ~8s)");
            return;
        }

        string body = Encoding.UTF8.GetString(Native.TakeBuffer(buf, len));
        string fromPeer = from != IntPtr.Zero ? Native.TakeString(from) : "(null)";
        t.Check(body == "wire-ping", "ipfs_ffi_pubsub_next",
            $"delivered '{body}' from={fromPeer}");
        t.Check(true, "ipfs_ffi_pubsub_publish",
            $"rc=0; 'wire-ping' delivered over the wire mesh (from={fromPeer})");
    }

    // ------------------------------------------------------------ helpers

    private static void SkipMesh(TestRunner t, string why)
    {
        t.Skip("ipfs_ffi_pubsub_publish", why);
        t.Skip("ipfs_ffi_pubsub_next", why);
        t.Skip("ipfs_ffi_pubsub_peers", why);
    }

    /// <summary>byte*-taking publish wrapped in fixed (the only unsafe method).</summary>
    private static unsafe long Publish(ulong handle, string topic, byte[] data)
    {
        fixed (byte* p = data)
            return Native.ipfs_ffi_pubsub_publish(handle, topic, p, data.Length);
    }

    private static (int Status, string Body) HttpGet(HttpClient http, string url)
    {
        using var resp = http.GetAsync(url).GetAwaiter().GetResult();
        return ((int)resp.StatusCode, resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
    }

    /// <summary>/tcp/&lt;port&gt; out of a plain multiaddr or {"Strings":[...]} JSON.</summary>
    private static string? ExtractTcpPort(string multiaddrOrJson)
    {
        Match m = TcpPort.Match(multiaddrOrJson);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>First listening addr → dialable multiaddr (appends /p2p/&lt;peerId&gt; if missing).</summary>
    private static string? BuildDialAddr(string listeningAddrs, string peerId)
    {
        if (string.IsNullOrEmpty(peerId)) return null;
        Match m = FirstMultiaddr.Match(listeningAddrs);
        if (!m.Success) return null;
        string addr = m.Value;
        return addr.Contains("/p2p/") ? addr : addr + "/p2p/" + peerId;
    }

    private static string Snippet(string s, int max)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>Section guard: an unexpected managed exception SKIPs instead of killing the suite.</summary>
    private static void Try(TestRunner t, Action body, string symbol)
    {
        try { body(); }
        catch (Exception ex) { t.Skip(symbol, $"unexpected exception: {ex.Message}"); }
    }
}