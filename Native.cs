using System.Runtime.InteropServices;
using System.Text;

namespace Cipfs;

/// <summary>
/// Complete bindings over include/ipfs/ffi/ffi.h (v0.6.7) — all 54 exported
/// ipfs_ffi_* symbols, verified 1:1 against the archive with nm.
///
/// Ownership rules (from the header):
///   - const char* returns (version, last_error) are STATIC: take as IntPtr,
///     copy, NEVER free (the LPUTF8Str return marshaller free()s and aborts).
///   - char* returns are malloc'd: IntPtr + Native.TakeString (frees via
///     ipfs_ffi_free_string).
///   - unixfs_cat / block_get / pubsub_next uint8_t** buffers: free with
///     Native.TakeBuffer / ipfs_ffi_free_buffer.
/// </summary>
public static unsafe partial class Native
{
    private const string Lib = "ipfs";

    // Counters so the coverage report can prove the free/diagnostic symbols ran.
    public static int StringsFreed;
    public static int BuffersFreed;
    public static int ErrorReads;

    // --- error handling ---

    /// <summary>Static const char* — copy only, never free.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_last_error();

    [LibraryImport(Lib)]
    public static partial void ipfs_ffi_free_string(IntPtr s);

    [LibraryImport(Lib)]
    public static partial void ipfs_ffi_free_buffer(IntPtr buf);

    // --- version ---

    /// <summary>Static const char* — copy only, never free.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_version();

    // --- repo initialization ---

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_init_repo(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repoPath);

    /// <summary>kubo's networked-init name; always initializes swarm-ready.</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_init_repo_networked(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repoPath);

    /// <summary>
    /// init_repo + embedder overrides from config_json (Addresses.API,
    /// Addresses.Swarm, Bootstrap). 0 on success, -1 + last_error.
    /// </summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_init_repo_with_config(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repoPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson);

    // --- node lifecycle ---

    [LibraryImport(Lib)]
    public static partial ulong ipfs_ffi_node_start(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repoPath,
        byte online);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_node_stop(ulong handle);

    // --- node info (all malloc'd char*) ---

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_peer_id(ulong handle);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_listening_addrs(ulong handle);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_id(ulong handle);

    /// <summary>JSON {"Strings":[api multiaddr]} — live bound addr or repo config.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_api_addrs(ulong handle);

    // --- swarm ---

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_node_connect(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string addr);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_swarm_peers(ulong handle);

    // --- unixfs ---

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void ProgressCb(nint imported, nint total, IntPtr userData);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_unixfs_add_bytes_with_progress(
        ulong handle, byte* data, nint length, ProgressCb progressCb, IntPtr userData);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_unixfs_add_bytes(
        ulong handle, byte* data, nint length);

    /// <summary>0 on success; buffer freed via Native.TakeBuffer.</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_unixfs_cat(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cidStr,
        out IntPtr outBuf,
        out nint outLen);

    // --- block API ---

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_block_put(
        ulong handle, byte* data, nint length);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_block_get(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cidStr,
        out IntPtr outBuf,
        out nint outLen);

    /// <summary>Block size in bytes, or -1 with last_error.</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_block_stat(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cidStr);

    // --- nostr (all key material is 64-hex secp256k1) ---

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_generate_key();

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_get_public_key(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sk);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_event_sign(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sk,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string content,
        int kind);

    /// <summary>Sign with tags attached; tags_json e.g. [["t","x"],["r","url"]].</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_note(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sk,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string content,
        int kind,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string tagsJson);

    /// <summary>Publish signed event JSON to one relay. 0 ok / -1 fail.</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_relay_publish(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string relayUrl,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string signedEventJson);

    /// <summary>NIP-04 (kind 4) / NIP-44 (kind 44). malloc'd ciphertext/plaintext.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_dm_encrypt(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string skHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string peerHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string plaintext,
        long kind);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_dm_decrypt(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string skHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string peerHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string payload,
        long kind);

    /// <summary>Blocking REQ; JSON array string ("[]" if none), NULL on dial/write failure.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_relay_query(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string relayUrl,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filterJson,
        long timeoutSecs);

    /// <summary>NIP-59: send returns signed kind-1059 wrap JSON for a kind-14 rumor.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_giftwrap_send(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string skHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string toHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    /// <summary>Unwrap wrap JSON -> rumor JSON.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_giftwrap_recv(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string skHex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string wrapJson);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_event_verify(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string eventJson);

    /// <summary>PIP quorum check: seal JSON + JSON array of attestation events
    /// (+ optional JSON array of member pubkeys, null = no membership check)
    /// -> malloc'd result JSON.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_pip_seal_verify(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sealJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string attestEventsJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? membersJson,
        int quorum);

    /// <summary>PIP membership join (kind 39082): members_json is a JSON array
    /// of 64-hex pubkeys; returns the signed event JSON.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_pip_join(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sk,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string rootId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string membersJson);

    // --- git ---

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_git_clone(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte bare);

    [LibraryImport(Lib)]
    public static partial ulong ipfs_ffi_git_open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_git_repo_head(ulong handle);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_git_repo_free(ulong handle);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_git_init(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte bare);

    // --- libp2p standalone host ---

    [LibraryImport(Lib)]
    public static partial ulong ipfs_ffi_libp2p_host_new();

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_libp2p_host_close(ulong handle);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_libp2p_host_peer_id(ulong handle);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_libp2p_host_listening_addrs(ulong handle);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_libp2p_host_connect(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string addr);

    // --- pubsub (wire-routed gossipsub between FFI in-process nodes) ---

    /// <summary>0 on success, -1 with last_error.</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_pubsub_publish(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string topic,
        byte* data,
        nint length);

    /// <summary>Subscription handle (0 = error).</summary>
    [LibraryImport(Lib)]
    public static partial ulong ipfs_ffi_pubsub_subscribe(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string topic);

    /// <summary>1 = delivered (*out malloc'd, *from_out malloc'd or NULL),
    /// 0 = timeout, -1 = error.</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_pubsub_next(
        ulong subHandle, long timeoutMs,
        out IntPtr outBuf, out nint outLen, out IntPtr fromOut);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_pubsub_unsubscribe(ulong subHandle);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_pubsub_peers(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string topic);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_pubsub_ls(ulong handle);

    // --- serving ---

    /// <summary>Writable CoreAPI listener; NULL multiaddr -> repo config.
    /// Loopback-only unless IPFS_FFI_ALLOW_NON_LOOPBACK_API=1.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_start_api(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string multiaddr);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_start_gateway(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string multiaddr);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_node_add_static(
        ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string prefix,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dir);

    /// <summary>Drains the process-global v2 log ring; never NULL on success.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_get_logs();

    /// <summary>Process-global yamux payload byte totals. 1 on success.</summary>
    [LibraryImport(Lib)]
    public static partial int ipfs_ffi_bw_totals(out ulong totalIn, out ulong totalOut);

    // --- commands ---

    /// <summary>In-process command dispatch (argv WITHOUT leading "ipfs" token).
    /// Returns the command's emitted body, malloc'd.</summary>
    /// <summary>argv is a NULL-terminated char** built by the caller; the body is a malloc'd char*.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_run_command_on_node(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repoPath,
        ulong handle,
        int argc,
        IntPtr argv);

    // --- helpers ---

    /// <summary>Copy a static const char* (version / last_error); never free.</summary>
    public static string TakeStaticString(IntPtr p) =>
        p == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(p) ?? string.Empty;


    // --- Tier-2 surface (v0.6.7 batch 2) -------------------------------------

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_pin_add(ulong handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cid_base58);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_relay_start(ulong handle);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_store_export(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repo_path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string output_car);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_store_import(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repo_path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string car_path);

    /// <summary>
    /// Crawl relays for nostr events. seeders is a NULL-terminated char** (pass
    /// IntPtr.Zero for none); out_ok/out_total are optional (null allowed).
    /// </summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_crawl(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? repo_path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? relays_file,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? shitlist_file,
        int workers, long timeout_ms, int fetch_online,
        IntPtr seeders, ref int out_ok, ref int out_total);

    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_asmap_export(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repo_path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string csv_path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? output_raw);

    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_observed_addrs(ulong handle);

    /// <summary>The node's reserved circuit (relay) addresses, newline-joined and malloc'd;
    /// NULL (with <see cref="ipfs_ffi_last_error"/>) when no reservation is active.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_node_circuit_addrs(ulong handle);

    // --- Batch 3: negentropy sync + nostr hybrid routing (v0.6.7) -------------

    /// <summary>
    /// Negentropy (strfry) set reconciliation between the repo's nostr store and
    /// one relay. kinds is a NULL-terminated int array (IntPtr.Zero for none);
    /// out_have/out_need/out_fetched/out_pushed are optional (null allowed).
    /// 0 ok, -1 failed (LastError).
    /// </summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_negsync(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string repo_path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string relay_url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filter_json,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? author_hex,
        long since, IntPtr kinds,
        int fetch_missing, int push_local,
        out int out_have, out int out_need,
        out int out_fetched, out int out_pushed);

    /// <summary>Announce a CID as a kind-30023 provider record on a relay.
    /// 0 ok, -1 failed (LastError).</summary>
    [LibraryImport(Lib)]
    public static partial long ipfs_ffi_nostr_announce_cid(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string relay_url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cid,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string multiaddr,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string seckey_hex);

    /// <summary>Resolve a CID to its provider multiaddr (free-string), or
    /// IntPtr.Zero + LastError when no record is known.</summary>
    [LibraryImport(Lib)]
    public static partial IntPtr ipfs_ffi_nostr_resolve_cid(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string relay_url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cid);

    /// <summary>
    /// Marshal a string list to a NULL-terminated char** (IntPtr.Zero when
    /// null/empty). The table is pinned by the caller-scoped GHandle inside
    /// GCharTable; simpler: the table lives in a heap byte[] pinned for the
    /// duration, returned with its pin.
    /// </summary>
    public static unsafe (IntPtr Pointer, GCHandle Pin) PinCharPointerArray(string[]? items)
    {
        if (items == null || items.Length == 0) return (IntPtr.Zero, default);
        int n = items.Length + 1;
        byte[][] strs = new byte[n][];
        for (int i = 0; i < n; i++)
        {
            strs[i] = i < items.Length ? NullTerminated(items[i]) : new byte[1];
        }
        // pin each string, collect pointers, pin the pointer table
        var pins = new GCHandle[n];
        IntPtr[] table = new IntPtr[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                pins[i] = GCHandle.Alloc(strs[i], GCHandleType.Pinned);
                table[i] = pins[i].AddrOfPinnedObject();
            }
        }
        catch
        {
            foreach (var p in pins) if (p.IsAllocated) p.Free();
            throw;
        }
        byte[] raw = new byte[n * IntPtr.Size];
        fixed (byte* rp = raw)
        {
            IntPtr* rp2 = (IntPtr*)rp;
            for (int i = 0; i < n; i++) rp2[i] = table[i];
        }
        var tablePin = GCHandle.Alloc(raw, GCHandleType.Pinned);
        return (tablePin.AddrOfPinnedObject(), tablePin);
    }

    /// <summary>Pin an int[] to a NULL-terminated int* (IntPtr.Zero when null/empty).</summary>
    public static unsafe (IntPtr Pointer, GCHandle Pin) PinIntArray(int[]? items)
    {
        if (items == null || items.Length == 0) return (IntPtr.Zero, default);
        int[] copy = new int[items.Length + 1];
        Array.Copy(items, copy, items.Length);
        var pin = GCHandle.Alloc(copy, GCHandleType.Pinned);
        return (pin.AddrOfPinnedObject(), pin);
    }

    private static byte[] NullTerminated(string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        byte[] term = new byte[b.Length + 1];
        Array.Copy(b, term, b.Length);
        return term;
    }

    public static string LastError()
    {
        ErrorReads++;
        return TakeStaticString(ipfs_ffi_last_error());
    }

    /// <summary>Copy a malloc'd char* to managed and free the native side.</summary>
    public static string TakeString(IntPtr p)
    {
        if (p == IntPtr.Zero)
            throw new InvalidOperationException($"native call returned NULL: {LastError()}");
        try
        {
            return Marshal.PtrToStringUTF8(p) ?? string.Empty;
        }
        finally
        {
            StringsFreed++;
            ipfs_ffi_free_string(p);
        }
    }

    /// <summary>Copy a malloc'd uint8_t* buffer to managed and free it.</summary>
    public static byte[] TakeBuffer(IntPtr p, nint len)
    {
        if (p == IntPtr.Zero || len <= 0) return Array.Empty<byte>();
        var bytes = new byte[len];
        try
        {
            Marshal.Copy(p, bytes, 0, (int)len);
        }
        finally
        {
            BuffersFreed++;
            ipfs_ffi_free_buffer(p);
        }
        return bytes;
    }
}