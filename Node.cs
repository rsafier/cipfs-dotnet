using System.Runtime.InteropServices;
using System.Text.Json;

namespace Cipfs;

/// <summary>Peer identity as returned by <c>ipfs_ffi_node_id</c>.</summary>
public readonly record struct NodeIdentity(string Id, string PublicKey);

/// <summary>
/// Productized wrapper over the node-scoped ipfs_ffi_* surface. Owns the
/// native handle; Dispose stops the node. Failed calls throw IpfsException
/// carrying the native last_error.
/// </summary>
public sealed unsafe class Node : IDisposable
{
    private readonly string _repoPath;
    private ulong _handle;
    private bool _stopped;

    private Node(ulong handle, string repoPath)
    {
        _handle = handle;
        _repoPath = repoPath;
    }

    public ulong Handle => _handle;

    /// <summary>The repo path this node was started on.</summary>
    public string RepoPath => _repoPath;

    // --- factories -----------------------------------------------------------

    /// <summary>ipfs_ffi_init_repo — fresh repo at path (parents created).</summary>
    public static void InitRepo(string path)
    {
        long rc = Native.ipfs_ffi_init_repo(path);
        if (rc != 0) throw new IpfsException("ipfs_ffi_init_repo", rc);
    }

    /// <summary>kubo's networked-init name; always initializes swarm-ready.</summary>
    public static void InitRepoNetworked(string path)
    {
        long rc = Native.ipfs_ffi_init_repo_networked(path);
        if (rc != 0) throw new IpfsException("ipfs_ffi_init_repo_networked", rc);
    }

    /// <summary>init_repo + typed embedder overrides (see NodeConfig).</summary>
    public static void InitRepoWithConfig(string path, NodeConfig config)
    {
        long rc = Native.ipfs_ffi_init_repo_with_config(path, config.ToJson());
        if (rc != 0) throw new IpfsException("ipfs_ffi_init_repo_with_config", rc);
    }

    /// <summary>
    /// Starts a node on an existing repo. online=true binds the swarm listener
    /// (async — the bound port is not readable via listening_addrs because the
    /// library never assigns bound_swarm_port).
    /// </summary>
    public static Node Start(string repoPath, bool online = false)
    {
        ulong h = Native.ipfs_ffi_node_start(repoPath, online ? (byte)1 : (byte)0);
        if (h == 0) throw new IpfsException("ipfs_ffi_node_start", 0);
        return new Node(h, repoPath);
    }

    // --- identity / addresses --------------------------------------------------

    public string PeerId => Take("ipfs_ffi_node_peer_id", Native.ipfs_ffi_node_peer_id(_handle));

    /// <summary>Parsed {"id":…,"public_key":…} JSON from ipfs_ffi_node_id.</summary>
    public NodeIdentity Identity
    {
        get
        {
            string json = Take("ipfs_ffi_node_id", Native.ipfs_ffi_node_id(_handle));
            using JsonDocument doc = JsonDocument.Parse(json);
            return new NodeIdentity(
                doc.RootElement.GetProperty("id").GetString() ?? string.Empty,
                doc.RootElement.GetProperty("public_key").GetString() ?? string.Empty);
        }
    }

    /// <summary>Newline-separated swarm addresses from the repo config.</summary>
    public IReadOnlyList<string> ListeningAddrs =>
        SplitLines("ipfs_ffi_node_listening_addrs", Native.ipfs_ffi_node_listening_addrs(_handle));

    public IReadOnlyList<string> ApiAddrs =>
        Strings("ipfs_ffi_node_api_addrs", Native.ipfs_ffi_node_api_addrs(_handle));

    public IReadOnlyList<string> SwarmPeers =>
        Strings("ipfs_ffi_swarm_peers", Native.ipfs_ffi_swarm_peers(_handle));

    // --- content ---------------------------------------------------------------

    /// <summary>Adds bytes to unixfs; returns the content id (CID).</summary>
    public string AddUnixfs(byte[] data)
    {
        fixed (byte* p = data)
        {
            IntPtr r = Native.ipfs_ffi_unixfs_add_bytes(_handle, p, data.Length);
            if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_unixfs_add_bytes", -1);
            return Native.TakeString(r);
        }
    }

    /// <summary>Adds bytes with a progress callback (imported-bytes so far).</summary>
    public string AddUnixfsWithProgress(byte[] data, Action<long> progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        Native.ProgressCb cb = (imported, _, _) => progress(imported);
        fixed (byte* p = data)
        {
            IntPtr r = Native.ipfs_ffi_unixfs_add_bytes_with_progress(_handle, p, data.Length, cb, IntPtr.Zero);
            if (r == IntPtr.Zero)
                throw new IpfsException("ipfs_ffi_unixfs_add_bytes_with_progress", -1);
            return Native.TakeString(r);
        }
    }

    public byte[] CatUnixfs(string cid)
    {
        long rc = Native.ipfs_ffi_unixfs_cat(_handle, cid, out IntPtr buf, out nint len);
        if (rc != 0) throw new IpfsException("ipfs_ffi_unixfs_cat", rc);
        return Native.TakeBuffer(buf, len);
    }

    /// <summary>Stores raw bytes as a block; returns the CID.</summary>
    public string PutBlock(byte[] data)
    {
        fixed (byte* p = data)
        {
            IntPtr r = Native.ipfs_ffi_block_put(_handle, p, data.Length);
            if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_block_put", -1);
            return Native.TakeString(r);
        }
    }

    public byte[] GetBlock(string cid)
    {
        long rc = Native.ipfs_ffi_block_get(_handle, cid, out IntPtr buf, out nint len);
        if (rc != 0) throw new IpfsException("ipfs_ffi_block_get", rc);
        return Native.TakeBuffer(buf, len);
    }

    /// <summary>Block size in bytes; throws IpfsException for unknown CIDs.</summary>
    public long BlockStat(string cid)
    {
        long size = Native.ipfs_ffi_block_stat(_handle, cid);
        if (size < 0) throw new IpfsException("ipfs_ffi_block_stat", size);
        return size;
    }

    // --- ops ---------------------------------------------------------------------

    /// <summary>
    /// In-process command dispatch. argv carries the command WITHOUT the
    /// leading "ipfs" token (e.g. RunCommand("id"), RunCommand("repo", "stat")).
    /// </summary>
    public string RunCommand(params string[] argv)
    {
        if (argv.Length == 0) throw new ArgumentException("argv must not be empty", nameof(argv));
        // C wants a NULL-terminated char** of NUL-terminated UTF-8; pinning the
        // managed strings directly would pin UTF-16, so build UTF-8 byte arrays.
        IntPtr[] ptrs = new IntPtr[argv.Length + 1];
        GCHandle[] pins = new GCHandle[argv.Length];
        try
        {
            for (int i = 0; i < argv.Length; i++)
            {
                byte[] u8 = System.Text.Encoding.UTF8.GetBytes(argv[i] + "\0");
                pins[i] = GCHandle.Alloc(u8, GCHandleType.Pinned);
                ptrs[i] = pins[i].AddrOfPinnedObject();
            }
            ptrs[argv.Length] = IntPtr.Zero;   // NULL terminator c-ipfs expects
            IntPtr arr = System.Runtime.InteropServices.Marshal.AllocHGlobal(IntPtr.Size * ptrs.Length);
            try
            {
                for (int i = 0; i < ptrs.Length; i++)
                    System.Runtime.InteropServices.Marshal.WriteIntPtr(arr, i * IntPtr.Size, ptrs[i]);
                IntPtr r = Native.ipfs_ffi_run_command_on_node(_repoPath, _handle, argv.Length, arr);
                if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_run_command_on_node", -1);
                return Native.TakeString(r);
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(arr); }
        }
        finally
        {
            foreach (var pin in pins) if (pin.IsAllocated) pin.Free();
        }
    }

    /// <summary>Dials a peer. Include /p2p/&lt;peerid&gt; for the v2 fast path.</summary>
    public void Connect(string multiaddr)
    {
        long rc = Native.ipfs_ffi_node_connect(_handle, multiaddr);
        if (rc != 0) throw new IpfsException("ipfs_ffi_node_connect", rc);
    }

    // --- serving -------------------------------------------------------------------

    /// <summary>Starts the writable CoreAPI listener; returns the bound multiaddr.</summary>
    public string StartApi(string multiaddr = "/ip4/127.0.0.1/tcp/0")
    {
        IntPtr r = Native.ipfs_ffi_node_start_api(_handle, multiaddr);
        if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_node_start_api", -1);
        return Native.TakeString(r);
    }

    /// <summary>Starts the gateway listener; returns the bound multiaddr.</summary>
    public string StartGateway(string multiaddr = "/ip4/127.0.0.1/tcp/0")
    {
        IntPtr r = Native.ipfs_ffi_node_start_gateway(_handle, multiaddr);
        if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_node_start_gateway", -1);
        return Native.TakeString(r);
    }

    /// <summary>Registers a static dir on the gateway. Call BEFORE StartGateway.</summary>
    public void AddStatic(string prefix, string dir)
    {
        long rc = Native.ipfs_ffi_node_add_static(handle: _handle, prefix, dir);
        if (rc != 0) throw new IpfsException("ipfs_ffi_node_add_static", rc);
    }

    // --- pubsub -----------------------------------------------------------------------

    public Subscription Subscribe(string topic)
    {
        ulong sub = Native.ipfs_ffi_pubsub_subscribe(_handle, topic);
        if (sub == 0) throw new IpfsException("ipfs_ffi_pubsub_subscribe", 0);
        return new Subscription(sub, topic);
    }

    /// <summary>
    /// Publishes bytes to a topic. Succeeds with zero wire peers (rc 0) and
    /// local subscribers hear their own publishes (kubo semantics).
    /// </summary>
    public void Publish(string topic, byte[] data)
    {
        fixed (byte* p = data)
        {
            long rc = Native.ipfs_ffi_pubsub_publish(_handle, topic, p, data.Length);
            if (rc != 0) throw new IpfsException("ipfs_ffi_pubsub_publish", rc);
        }
    }

    public IReadOnlyList<string> PubsubPeers(string topic) =>
        Strings("ipfs_ffi_pubsub_peers", Native.ipfs_ffi_pubsub_peers(_handle, topic));

    public IReadOnlyList<string> PubsubList() =>
        Strings("ipfs_ffi_pubsub_ls", Native.ipfs_ffi_pubsub_ls(_handle));

    // --- lifecycle ----------------------------------------------------------------------

    public void Stop()
    {
        if (_stopped || _handle == 0) return;
        _stopped = true;
        long rc = Native.ipfs_ffi_node_stop(_handle);
        if (rc != 0) throw new IpfsException("ipfs_ffi_node_stop", rc);
        _handle = 0;
    }

    public void Dispose()
    {
        try { Stop(); }
        catch { /* best effort during dispose */ }
    }

    // --- helpers ---------------------------------------------------------------------------

    private static string Take(string symbol, IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) throw new IpfsException(symbol, -1);
        return Native.TakeString(ptr);
    }

    private static IReadOnlyList<string> SplitLines(string symbol, IntPtr ptr)
    {
        string s = Take(symbol, ptr);
        return s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Parses {"Strings":[…]} JSON (or a plain string); empty → [].</summary>
    private static IReadOnlyList<string> Strings(string symbol, IntPtr ptr)
    {
        string s = Take(symbol, ptr);
        if (string.IsNullOrWhiteSpace(s)) return [];
        string trimmed = s.Trim();
        if (trimmed.StartsWith('{'))
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Strings", out JsonElement arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (JsonElement e in arr.EnumerateArray())
                    list.Add(e.GetString() ?? string.Empty);
                return list;
            }
        }
        return [trimmed];
    }


    /// <summary>
    /// Pins a CID into the repo (recursive). Accepts bare base58 CID or a
    /// full /ipfs/&lt;cid&gt; path. 0 on success.
    /// </summary>
    public void PinAdd(string cid)
    {
        long rc = Native.ipfs_ffi_pin_add(_handle, cid);
        if (rc != 0) throw new IpfsException("ipfs_ffi_pin_add", rc);
    }

    /// <summary>
    /// Starts the node's built-in NIP-01 nostr relay. Requires Nostr.Relay
    /// enabled in the repo config (Nostr.Relay.Enabled/Port in config file);
    /// true when the listener is up.
    /// </summary>
    public bool NostrRelayStart() =>
        Native.ipfs_ffi_nostr_relay_start(_handle) == 0;

    /// <summary>
    /// The node's observed addresses (Identify observedAddr), or an empty
    /// list when none have been recorded yet.
    /// </summary>
    public IReadOnlyList<string> ObservedAddrs
    {
        get
        {
            IntPtr p = Native.ipfs_ffi_node_observed_addrs(_handle);
            if (p == IntPtr.Zero)
            {
                Native.LastError(); // consume diagnostic
                return Array.Empty<string>();
            }
            return Native.TakeString(p).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    /// <summary>Exports the repo's nostr event store to a CAR file. 0 ok.</summary>
    public static bool NostrStoreExport(string repoPath, string outputCar) =>
        Native.ipfs_ffi_nostr_store_export(repoPath, outputCar) == 0;

    /// <summary>Imports a nostr store CAR into a repo. 0 ok.</summary>
    public static bool NostrStoreImport(string repoPath, string carPath) =>
        Native.ipfs_ffi_nostr_store_import(repoPath, carPath) == 0;

    /// <summary>
    /// Runs the nostr relay crawler offline (fetch_online=false) and returns
    /// (stored, harvested) counts. relaysFile/shitlistFile may be null.
    /// </summary>
    public static (int Stored, int Total) NostrCrawl(string repoPath,
        string? relaysFile = null, string? shitlistFile = null,
        string[]? seeders = null, int workers = 2, long timeoutMs = 5000)
    {
        var (sp, spPin) = Native.PinCharPointerArray(seeders);
        try
        {
            int ok = 0, total = 0;
            long rc = Native.ipfs_ffi_nostr_crawl(
                repoPath, relaysFile, shitlistFile, workers, timeoutMs, 0,
                sp, ref ok, ref total);
            if (rc != 0) throw new IpfsException("ipfs_ffi_nostr_crawl", rc);
            return (ok, total);
        }
        finally { if (spPin.IsAllocated) spPin.Free(); }
    }

    /// <summary>
    /// Loads a kubo-style AS map CSV (cidr,asn lines) into the repo and
    /// exports it as an IPNS v2 raw asmap block. Returns the CID string.
    /// </summary>
    public static bool AsmapExport(string repoPath, string csvPath, string outputRaw) =>
        Native.ipfs_ffi_asmap_export(repoPath, csvPath, outputRaw) == 0;

    /// <summary>Result of a negentropy reconciliation against one relay.</summary>
    public readonly record struct NegSyncResult(int Have, int Need, int Fetched, int Pushed);

    /// <summary>
    /// Negentropy (strfry) set reconciliation between the repo's nostr store
    /// and one relay. filterJson is a NIP-01 filter object ("{}" = everything);
    /// authorHex/since/kinds narrow it (kinds null = all). fetchMissing pulls
    /// the ids the relay has that we lack and stores them; pushLocal publishes
    /// our extra events back. 0 ok.
    /// </summary>
    public static NegSyncResult NegSync(string repoPath, string relayUrl,
        string filterJson = "{}", string? authorHex = null, long since = 0,
        int[]? kinds = null, bool fetchMissing = true, bool pushLocal = true)
    {
        var (kp, kpin) = Native.PinIntArray(kinds);
        try
        {
            long rc = Native.ipfs_ffi_nostr_negsync(
                repoPath, relayUrl, filterJson, authorHex, since, kp,
                fetchMissing ? 1 : 0, pushLocal ? 1 : 0,
                out int have, out int need, out int fetched, out int pushed);
            if (rc != 0) throw new IpfsException("ipfs_ffi_nostr_negsync", rc);
            return new NegSyncResult(have, need, fetched, pushed);
        }
        finally { if (kpin.IsAllocated) kpin.Free(); }
    }

    /// <summary>
    /// Announce a CID as a kind-30023 IPFS provider record on a nostr relay,
    /// signed with the 64-hex secp256k1 privkey. 0 ok.
    /// </summary>
    public static void AnnounceCid(string relayUrl, string cid, string multiaddr, string seckeyHex)
    {
        long rc = Native.ipfs_ffi_nostr_announce_cid(relayUrl, cid, multiaddr, seckeyHex);
        if (rc != 0) throw new IpfsException("ipfs_ffi_nostr_announce_cid", rc);
    }

    /// <summary>
    /// Resolve a CID back to its provider multiaddr from a relay, or null when
    /// no provider record is known.
    /// </summary>
    public static string? ResolveCid(string relayUrl, string cid)
    {
        IntPtr p = Native.ipfs_ffi_nostr_resolve_cid(relayUrl, cid);
        if (p == IntPtr.Zero) { Native.LastError(); return null; }
        return Native.TakeString(p);
    }
}