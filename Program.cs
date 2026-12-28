using Cipfs;

var t = new TestRunner();

t.Section("version & error handling");
string version = Native.TakeStaticString(Native.ipfs_ffi_version());
t.Check(version.Length > 0, "ipfs_ffi_version", version);

NostrTests.Run(t);
NodeTests.Run(t);
HostServingTests.Run(t);
GitTests.Run(t);
ApiTests.Run(t);
FleetTests.Run(t);
Tier2Tests.Run(t);

// The watch/sync suite brings up its own dark repo node (offline; pin and
// name publish are local ops, so no swarm is needed).
{
    string watchRepo = Path.Combine(Path.GetTempPath(), "cipfs-watchrepo-" + Guid.NewGuid().ToString("N"));
    try
    {
        Node.InitRepo(watchRepo);
        using Node watchNode = Node.Start(watchRepo, online: false);
        WatchSyncTests.Run(t, watchNode);
    }
    finally { try { Directory.Delete(watchRepo, recursive: true); } catch { } }
}

t.Section("memory & diagnostics");
t.Check(Native.StringsFreed > 0, "ipfs_ffi_free_string", $"{Native.StringsFreed} malloc'd strings freed");
t.Check(Native.BuffersFreed > 0, "ipfs_ffi_free_buffer", $"{Native.BuffersFreed} binary buffers freed");
t.Check(Native.ErrorReads > 0, "ipfs_ffi_last_error", $"{Native.ErrorReads} reads (latest: \"{Native.LastError()}\")");

t.Coverage(AllSymbols.Symbols);
Console.WriteLine();
Console.WriteLine(t.Failed == 0
    ? $"DONE — {t.Passed} pass / {t.Skipped} skip / 0 fail. libipfs.a fully bound & exercised from C# (Native AOT)."
    : $"DONE — {t.Failed} check(s) FAILED.");
return t.Failed == 0 ? 0 : 1;

/// <summary>Every function exported by libipfs.a (nm-verified against ffi.h v0.6.7).</summary>
static class AllSymbols
{
    public static readonly string[] Symbols =
    [
        "ipfs_ffi_version",
        "ipfs_ffi_last_error", "ipfs_ffi_free_string", "ipfs_ffi_free_buffer",
        "ipfs_ffi_init_repo", "ipfs_ffi_init_repo_networked", "ipfs_ffi_init_repo_with_config",
        "ipfs_ffi_node_start", "ipfs_ffi_node_stop",
        "ipfs_ffi_node_peer_id", "ipfs_ffi_node_listening_addrs", "ipfs_ffi_node_id", "ipfs_ffi_node_api_addrs",
        "ipfs_ffi_node_connect", "ipfs_ffi_swarm_peers",
        "ipfs_ffi_unixfs_add_bytes", "ipfs_ffi_unixfs_add_bytes_with_progress", "ipfs_ffi_unixfs_cat",
        "ipfs_ffi_block_put", "ipfs_ffi_block_get", "ipfs_ffi_block_stat",
        "ipfs_ffi_nostr_generate_key", "ipfs_ffi_nostr_get_public_key", "ipfs_ffi_nostr_event_sign",
        "ipfs_ffi_nostr_note", "ipfs_ffi_nostr_relay_publish", "ipfs_ffi_nostr_dm_encrypt",
        "ipfs_ffi_nostr_dm_decrypt", "ipfs_ffi_nostr_relay_query", "ipfs_ffi_nostr_giftwrap_send",
        "ipfs_ffi_nostr_giftwrap_recv", "ipfs_ffi_nostr_event_verify",
        "ipfs_ffi_git_clone", "ipfs_ffi_git_init", "ipfs_ffi_git_open", "ipfs_ffi_git_repo_head", "ipfs_ffi_git_repo_free",
        "ipfs_ffi_libp2p_host_new", "ipfs_ffi_libp2p_host_close", "ipfs_ffi_libp2p_host_peer_id",
        "ipfs_ffi_libp2p_host_listening_addrs", "ipfs_ffi_libp2p_host_connect",
        "ipfs_ffi_pubsub_publish", "ipfs_ffi_pubsub_subscribe", "ipfs_ffi_pubsub_next",
        "ipfs_ffi_pubsub_unsubscribe", "ipfs_ffi_pubsub_peers", "ipfs_ffi_pubsub_ls",
        "ipfs_ffi_node_start_api", "ipfs_ffi_node_start_gateway", "ipfs_ffi_node_add_static",
        "ipfs_ffi_get_logs", "ipfs_ffi_bw_totals",
        "ipfs_ffi_run_command_on_node",
        "ipfs_ffi_pin_add", "ipfs_ffi_nostr_relay_start",
        "ipfs_ffi_nostr_store_export", "ipfs_ffi_nostr_store_import",
        "ipfs_ffi_nostr_crawl", "ipfs_ffi_asmap_export",
        "ipfs_ffi_node_observed_addrs",
        "ipfs_ffi_nostr_negsync", "ipfs_ffi_nostr_announce_cid", "ipfs_ffi_nostr_resolve_cid",
    ];
}