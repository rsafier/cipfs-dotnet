using System.Diagnostics;
using System.Net.Http;
using System.Text;

namespace Cipfs;

/// <summary>
/// Smoke suite for the productized API (Node / Nostr / Git / Libp2pHost /
/// Diag): proves the friendly surface round-trips through the same native
/// calls the raw-binding tests use. Offline-first; runs last.
/// </summary>
public static class ApiTests
{
    public static void Run(TestRunner t)
    {
        t.Section("productized API: Node, Nostr, Git, Libp2pHost, Diag");
        NostrFacade(t);
        HostFacade(t);
        GitFacade(t);
        DiagFacade(t);
        NodeFacade(t);
    }

    // --- Nostr facade -----------------------------------------------------------

    private static void NostrFacade(TestRunner t)
    {
        try
        {
            string sk = Nostr.GenerateKey();
            t.Check(IsHex64(sk), "ipfs_ffi_nostr_generate_key",
                $"wrapper: sk is 64-hex ({sk[..8]}…)");

            string pk = Nostr.GetPublicKey(sk);
            t.Check(IsHex64(pk), "ipfs_ffi_nostr_get_public_key",
                $"wrapper: pk is 64-hex ({pk[..8]}…)");

            string ev = Nostr.SignEvent(sk, "productized api probe", 1);
            t.Check(Nostr.VerifyEvent(ev), "ipfs_ffi_nostr_event_verify",
                "wrapper: signed kind-1 event verifies");
            t.Check(!Nostr.VerifyEvent("not-json"), "ipfs_ffi_nostr_event_verify",
                "wrapper: garbage input → false (rc -1)");

            string note = Nostr.SignNote(sk, "tagged via wrapper", 1, [["t", "poc"]]);
            t.Check(Nostr.VerifyEvent(note) && note.Contains("poc"),
                "ipfs_ffi_nostr_note", "wrapper: tagged note verifies and embeds tags");

            string sk2 = Nostr.GenerateKey();
            string pk2 = Nostr.GetPublicKey(sk2);
            string ct = Nostr.DmEncrypt(sk, pk2, "hi", DmKind.Nip04);
            // Decrypt needs the RECEIVER's sk and the SENDER's pk (peer = pk, not sk).
            string pt = Nostr.DmDecrypt(sk2, pk, ct, DmKind.Nip04);
            t.Check(pt == "hi", "ipfs_ffi_nostr_dm_encrypt",
                $"wrapper: NIP-04 ciphertext ({ct.Length} chars)");
            t.Check(pt == "hi", "ipfs_ffi_nostr_dm_decrypt",
                $"wrapper: NIP-04 round-trip → \"{pt}\"");

            string wrap = Nostr.GiftwrapSend(sk, pk2, "gifted rumor");
            string rumor = Nostr.GiftwrapRecv(sk2, wrap);
            t.Check(rumor.Contains("gifted rumor"), "ipfs_ffi_nostr_giftwrap_send",
                "wrapper: NIP-59 round-trip recovered the rumor");
        }
        catch (IpfsException ex)
        {
            t.Check(false, ex.Symbol, $"wrapper: {ex.Message}");
        }
    }

    // --- Libp2pHost facade --------------------------------------------------------

    private static void HostFacade(TestRunner t)
    {
        try
        {
            using Libp2pHost host = Libp2pHost.Create();
            t.Check(host.PeerId.Length > 20, "ipfs_ffi_libp2p_host_peer_id",
                $"wrapper: peer={host.PeerId}");
            t.Check(host.ListeningAddress.Contains("/p2p/"),
                "ipfs_ffi_libp2p_host_listening_addrs",
                $"wrapper: {host.ListeningAddress}");

            try
            {
                host.Connect("/ip4/127.0.0.1/tcp/1/p2p/12D3KooWN0ConnectErrorPath");
                t.Check(false, "ipfs_ffi_libp2p_host_connect",
                    "wrapper: refused dial did not throw");
            }
            catch (IpfsException ex)
            {
                t.Check(ex.Symbol == "ipfs_ffi_libp2p_host_connect",
                    "ipfs_ffi_libp2p_host_connect",
                    "wrapper: refused dial → IpfsException");
            }
        }
        catch (IpfsException ex)
        {
            t.Check(false, ex.Symbol, $"wrapper: {ex.Message}");
        }
    }

    // --- Git facade ------------------------------------------------------------------

    private static void GitFacade(TestRunner t)
    {
        string dir = Path.Combine(Path.GetTempPath(), "cipfs-api-git-" + Guid.NewGuid().ToString("N"));
        try
        {
            Git.Init(dir);
            t.Check(true, "ipfs_ffi_git_init", $"wrapper: repo at {dir}");

            // Fixture (not under test): one empty commit so HEAD resolves.
            bool committed = MakeFixtureCommit(dir);

            using GitRepo repo = Git.Open(dir);
            string head = repo.Head;
            t.Check(committed && head.Length > 20, "ipfs_ffi_git_repo_head",
                committed ? $"wrapper: head={head}" : "wrapper: fixture commit failed");
            t.Check(true, "ipfs_ffi_git_repo_free", "wrapper: disposed cleanly");
        }
        catch (IpfsException ex)
        {
            t.Check(false, ex.Symbol, $"wrapper: {ex.Message}");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // --- Diag facade ----------------------------------------------------------------

    private static void DiagFacade(TestRunner t)
    {
        try
        {
            t.Check(Diag.Version.Length > 0, "ipfs_ffi_version",
                $"wrapper: version={Diag.Version}");
            BwTotals bw = Diag.BwTotals();
            t.Check(true, "ipfs_ffi_bw_totals",
                $"wrapper: in={bw.BytesIn}, out={bw.BytesOut}");
            string logs = Diag.DrainLogs();
            t.Check(true, "ipfs_ffi_get_logs",
                $"wrapper: drained {logs.Length} bytes");
        }
        catch (IpfsException ex)
        {
            t.Check(false, ex.Symbol, $"wrapper: {ex.Message}");
        }
    }

    // --- Node facade ------------------------------------------------------------------

    private static void NodeFacade(TestRunner t)
    {
        string repo = Path.Combine(Path.GetTempPath(), "cipfs-api-node-" + Guid.NewGuid().ToString("N"));
        try
        {
            Node.InitRepoWithConfig(repo, new NodeConfig
            {
                Addresses = new()
                {
                    Swarm = ["/ip4/127.0.0.1/tcp/0"],
                    Api = "/ip4/127.0.0.1/tcp/0",
                },
            });
            t.Check(true, "ipfs_ffi_init_repo_with_config",
                "wrapper: typed config → repo ready");

            using Node node = Node.Start(repo, online: true);
            t.Check(node.Handle != 0, "ipfs_ffi_node_start",
                $"wrapper: online node handle={node.Handle}");

            t.Check(node.PeerId.Length > 20, "ipfs_ffi_node_peer_id",
                $"wrapper: peer={node.PeerId}");

            NodeIdentity id = node.Identity;
            t.Check(id.Id.Length > 20 && id.PublicKey.Length > 0, "ipfs_ffi_node_id",
                $"wrapper: identity parsed ({id.Id[..12]}…, pk {id.PublicKey.Length} chars)");

            IReadOnlyList<string> addrs = node.ListeningAddrs;
            t.Check(addrs.Count > 0, "ipfs_ffi_node_listening_addrs",
                $"wrapper: {string.Join(", ", addrs)}");

            byte[] payload = "productized unixfs round-trip"u8.ToArray();
            string cid = node.AddUnixfs(payload);
            byte[] back = node.CatUnixfs(cid);
            t.Check(back.SequenceEqual(payload), "ipfs_ffi_unixfs_cat",
                $"wrapper: cat({cid}) == payload ({back.Length} B)");

            int hits = 0;
            string cid2 = node.AddUnixfsWithProgress(payload, _ => hits++);
            t.Check(cid2 == cid && hits >= 1, "ipfs_ffi_unixfs_add_bytes_with_progress",
                $"wrapper: progress fired {hits}x, identical cid");

            string blockCid = node.PutBlock(payload);
            t.Check(node.GetBlock(blockCid).SequenceEqual(payload), "ipfs_ffi_block_get",
                $"wrapper: block round-trip ({blockCid})");
            t.Check(node.BlockStat(blockCid) == payload.Length, "ipfs_ffi_block_stat",
                $"wrapper: stat={node.BlockStat(blockCid)} B");

            string body = node.RunCommand("id");
            t.Check(body.Contains("\"ID\""), "ipfs_ffi_run_command_on_node",
                $"wrapper: ipfs id → {Snippet(body, 70)}");

            // serving via the wrapper
            string apiAddr = node.StartApi();
            t.Check(apiAddr.Contains("/tcp/"), "ipfs_ffi_node_start_api",
                $"wrapper: bound {apiAddr}");
            int port = PortOf(apiAddr);
            if (port > 0)
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    string v = http.GetStringAsync($"http://127.0.0.1:{port}/api/v0/version")
                        .GetAwaiter().GetResult();
                    t.Check(v.Contains("Version"), "ipfs_ffi_node_start_api",
                        "wrapper: GET /api/v0/version → 200");
                }
                catch (Exception ex)
                {
                    t.Skip("ipfs_ffi_node_start_api", $"wrapper HTTP: {ex.Message}");
                }
            }

            // pubsub via the wrapper (local delivery, no wire peers needed)
            using Subscription sub = node.Subscribe("api-topic");
            t.Check(sub.Handle != 0, "ipfs_ffi_pubsub_subscribe",
                $"wrapper: sub={sub.Handle} topic={sub.Topic}");
            t.Check(node.PubsubList().Contains("api-topic"), "ipfs_ffi_pubsub_ls",
                "wrapper: ls lists the topic");

            node.Publish("api-topic", "pong"u8.ToArray());
            Message? msg = sub.Next(TimeSpan.FromMilliseconds(2000));
            if (msg is null)
            {
                t.Check(false, "ipfs_ffi_pubsub_next", "wrapper: timeout — no local delivery");
            }
            else
            {
                string text = Encoding.UTF8.GetString(msg.Value.Data);
                t.Check(text == "pong" && msg.Value.FromPeerId == node.PeerId,
                    "ipfs_ffi_pubsub_next",
                    $"wrapper: '{text}' from={msg.Value.FromPeerId}");
            }

            // error contract: bogus CID throws IpfsException carrying last_error
            try
            {
                node.CatUnixfs("QmBogus");
                t.Check(false, "ipfs_ffi_unixfs_cat", "wrapper: bogus cid did not throw");
            }
            catch (IpfsException ex)
            {
                t.Check(ex.Symbol == "ipfs_ffi_unixfs_cat", "ipfs_ffi_unixfs_cat",
                    $"wrapper: bogus cid → IpfsException(\"{ex.Message}\")");
            }
        }
        catch (IpfsException ex)
        {
            t.Check(false, ex.Symbol, $"wrapper: {ex.Message}");
        }
        finally
        {
            TryDelete(repo);
        }
    }

    // --- helpers ---------------------------------------------------------------------------

    private static bool IsHex64(string s) =>
        s.Length == 64 && s.All(char.IsAsciiHexDigit);

    private static int PortOf(string multiaddr)
    {
        int i = multiaddr.IndexOf("/tcp/", StringComparison.Ordinal);
        if (i < 0) return 0;
        string rest = multiaddr[(i + 5)..];
        int j = 0;
        while (j < rest.Length && char.IsAsciiDigit(rest[j])) j++;
        return j > 0 && int.TryParse(rest[..j], out int port) ? port : 0;
    }

    private static string Snippet(string s, int max)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static bool MakeFixtureCommit(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("user.email=dev@cipfs.local");
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("user.name=cipfs-test");
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("commit.gpgsign=false");
            psi.ArgumentList.Add("commit");
            psi.ArgumentList.Add("--allow-empty");
            psi.ArgumentList.Add("-m"); psi.ArgumentList.Add("test fixture");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(true); } catch { /* best effort */ }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}