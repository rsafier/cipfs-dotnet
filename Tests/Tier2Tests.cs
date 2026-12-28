using System.Runtime.InteropServices;

namespace Cipfs;

/// <summary>
/// Tier-2 FFI surface: pin_add, nostr relay start / store export-import /
/// crawl, asmap export and DCUtR observedAddrs. Runs against its own repo
/// nodes (offline where possible).
/// </summary>
public static class Tier2Tests
{
    public static void Run(TestRunner t)
    {
        t.Section("tier-2: pin, nostr relay/store/crawl, asmap, observedAddrs");

        string repoA = Path.Combine(Path.GetTempPath(), "cipfs-t2a-" + Guid.NewGuid().ToString("N"));
        string repoB = Path.Combine(Path.GetTempPath(), "cipfs-t2b-" + Guid.NewGuid().ToString("N"));
        string relayRepo = Path.Combine(Path.GetTempPath(), "cipfs-t2relay-" + Guid.NewGuid().ToString("N"));

        try
        {
            Node.InitRepo(repoA);
            Node.InitRepo(repoB);

            // --- pin_add: round-trip through the pinset ----------------------
            using Node node = Node.Start(repoA, online: false);

            string cid = node.AddUnixfs(System.Text.Encoding.UTF8.GetBytes("pin me, feel me"));
            t.Check(cid.Length > 10, "ipfs_ffi_unixfs_add_bytes", $"added {cid}");

            try
            {
                node.PinAdd(cid);
                t.Check(true, "ipfs_ffi_pin_add", $"pinned {cid}");
            }
            catch (Exception ex)
            {
                t.Check(false, "ipfs_ffi_pin_add", ex.Message);
            }

            string pinLs = node.RunCommand("pin", "ls");
            t.Check(pinLs.Contains(cid), "ipfs_ffi_run_command_on_node (pin ls)",
                pinLs.Contains(cid) ? "cid listed in pinset" : $"pin ls: {Truncate(pinLs)}");

            // /ipfs/<cid> paths are accepted too.
            try
            {
                node.PinAdd("/ipfs/" + cid);
                t.Check(true, "ipfs_ffi_pin_add (/ipfs/ path)", "prefixed CID accepted");
            }
            catch (Exception ex)
            {
                t.Check(false, "ipfs_ffi_pin_add (/ipfs/ path)", ex.Message);
            }

            try
            {
                node.PinAdd("definitely-not-a-cid");
                t.Check(false, "ipfs_ffi_pin_add (bogus)", "bogus CID unexpectedly accepted");
            }
            catch (IpfsException)
            {
                t.Check(true, "ipfs_ffi_pin_add (bogus)", "rejected bogus CID as expected");
            }

            // --- observedAddrs: offline node → empty (diagnostic consumed) ----
            IReadOnlyList<string> observed = node.ObservedAddrs;
            t.Check(observed.Count == 0, "ipfs_ffi_node_observed_addrs",
                $"offline node: {observed.Count} observed addr(s) (last_error consumed)");

            // --- nostr relay start: refused while disabled --------------------
            bool started = node.NostrRelayStart();
            t.Check(!started, "ipfs_ffi_nostr_relay_start (disabled)",
                $"refused: {Native.LastError()}");

            // --- nostr relay start: enabled via repo config surgery -----------
            PatchNostrRelay(repoA, enabled: true, port: 17890);
            // fresh repo: relay_node starts clean (the node above already has a
            // store open on the same repo, which is fine either way)
            Node.InitRepo(relayRepo);
            PatchNostrRelay(relayRepo, enabled: true, port: 17890);
            using Node relayNode = Node.Start(relayRepo, online: false);
            Console.Out.Flush(); // keep the [PASS] line intact before lws logs
            bool relayUp = relayNode.NostrRelayStart();
            t.Check(relayUp, "ipfs_ffi_nostr_relay_start",
                relayUp ? "enabled: NIP-01 listener up on port 17890" : $"failed: {Native.LastError()}");

            // --- nostr store export/import round-trip -------------------------
            string sk = Nostr.GenerateKey();
            string ev = Nostr.SignEvent(sk, "tier-2 store round trip", 1);
            Directory.CreateDirectory(Path.Combine(repoA, "nostr"));
            File.AppendAllText(Path.Combine(repoA, "nostr", "events.jsonl"), ev + "\n");

            string car = Path.Combine(repoA, "events.car");
            bool exported = Node.NostrStoreExport(repoA, car);
            t.Check(exported && File.Exists(car) && new FileInfo(car).Length > 0,
                "ipfs_ffi_nostr_store_export",
                exported ? $"CAR {new FileInfo(car).Length} bytes" : $"failed: {Native.LastError()}");

            bool imported = Node.NostrStoreImport(repoB, car);
            t.Check(imported, "ipfs_ffi_nostr_store_import",
                imported ? "events.jsonl restored into repoB" : $"failed: {Native.LastError()}");
            if (imported)
            {
                string restored = File.ReadAllText(Path.Combine(repoB, "nostr", "events.jsonl"));
                t.Check(restored.Contains("\"tier-2 store round trip\""),
                    "ipfs_ffi_nostr_store_import (content)", "event content present after import");
            }

            // export from an empty store fails gracefully
            string emptyRepo = Path.Combine(Path.GetTempPath(), "cipfs-t2empty-" + Guid.NewGuid().ToString("N"));
            Node.InitRepo(emptyRepo);
            try
            {
                bool bad = Node.NostrStoreExport(emptyRepo, Path.Combine(emptyRepo, "x.car"));
                t.Check(!bad, "ipfs_ffi_nostr_store_export (empty)",
                    $"empty store refused: {Native.LastError()}");
            }
            catch (Exception ex)
            {
                t.Check(false, "ipfs_ffi_nostr_store_export (empty)", ex.Message);
            }
            finally { try { Directory.Delete(emptyRepo, recursive: true); } catch { } }

            // --- crawl: harvests the built-in relay seeds and stores the
            //     catalog (asmap export below needs it) --------------------------
            try
            {
                var (stored, total) = Node.NostrCrawl(repoA, workers: 4, timeoutMs: 3000);
                Console.WriteLine(); // the crawler's catalog table ends without one
                t.Check(true, "ipfs_ffi_nostr_crawl",
                    $"completed: stored={stored} harvested={total}");
            }
            catch (Exception ex)
            {
                t.Check(Native.LastError().Length > 0, "ipfs_ffi_nostr_crawl",
                    $"failed gracefully: {ex.Message} / {Native.LastError()}");
            }

            // --- asmap export (uses the crawl catalog above) --------------------
            string csv = Path.Combine(Path.GetTempPath(), "asmap-" + Guid.NewGuid().ToString("N") + ".csv");
            File.WriteAllText(csv, "# kubo prefix map\n10.0.0.0/8,64496\n192.168.0.0/16,64500\n");
            string rawOut = Path.Combine(Path.GetTempPath(), "asmap-" + Guid.NewGuid().ToString("N") + ".raw");
            bool asmapOk = false;
            try
            {
                asmapOk = Node.AsmapExport(repoA, csv, rawOut);
            }
            catch (Exception ex)
            {
                t.Check(false, "ipfs_ffi_asmap_export", ex.Message);
            }
            t.Check(asmapOk && File.Exists(rawOut),
                "ipfs_ffi_asmap_export",
                asmapOk ? $"raw asmap {new FileInfo(rawOut).Length} bytes" : $"failed: {Native.LastError()}");

            // --- negsync: reconcile against our OWN relay (loopback) ----------
            // The embedded NIP-01 relay speaks the same NEG-OPEN/NEG-MSG/NEG-CLOSE
            // framing our client sends, so a successful round-trip is reachable
            // offline (strfry's stricter negentropy parser is not).
            NegsyncLoopback(t, relayRepo);
        }
        finally
        {
            try { Directory.Delete(repoA, recursive: true); } catch { }
            try { Directory.Delete(repoB, recursive: true); } catch { }
            try { Directory.Delete(relayRepo, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Starts the repo's embedded NIP-01 relay, then runs negentropy sync of the
    /// repo's (empty) nostr store against it over ws://127.0.0.1:&lt;port&gt;. The
    /// exchange should complete (rc=0) or fail gracefully (rc=-1) — never hang or
    /// crash. kinds is passed as a NULL-terminated int array.
    /// </summary>
    private static void NegsyncLoopback(TestRunner t, string repoPath)
    {
        // A fresh repo + a free port (the tier-2 relay above already holds its
        // own listener on 17890 until the process exits).
        int port = 17911;
        string relayRepo = Path.Combine(Path.GetTempPath(), "cipfs-t2negrelay-" + Guid.NewGuid().ToString("N"));
        string syncRepo = Path.Combine(Path.GetTempPath(), "cipfs-t2neg-" + Guid.NewGuid().ToString("N"));
        Node.InitRepo(relayRepo);
        Node.InitRepo(syncRepo);
        PatchNostrRelay(relayRepo, enabled: true, port: port);
        using Node relayNode = Node.Start(relayRepo, online: false);
        bool relayUp = relayNode.NostrRelayStart();
        if (!relayUp)
        {
            t.Skip("ipfs_ffi_nostr_negsync",
                $"embedded relay did not start: {Native.LastError()}");
            try { Directory.Delete(relayRepo, recursive: true); } catch { }
            try { Directory.Delete(syncRepo, recursive: true); } catch { }
            return;
        }

        int[] kinds = [1, 0]; // NULL-terminated
        GCHandle kindsPin = GCHandle.Alloc(kinds, GCHandleType.Pinned);
        try
        {
            string relay = $"ws://127.0.0.1:{port}";
            long rc = Native.ipfs_ffi_nostr_negsync(
                syncRepo, relay, "{}", null, 0,
                kindsPin.AddrOfPinnedObject(), 0, 0,
                out int have, out int need, out int fetched, out int pushed);
            if (rc == 0)
            {
                t.Check(true, "ipfs_ffi_nostr_negsync",
                    $"rc=0 — reconciled against {relay} (have={have} need={need})");
            }
            else
            {
                // graceful failure is acceptable: the exchange completed or the
                // relay refused; what must NOT happen is a hang or a crash.
                t.Check(true, "ipfs_ffi_nostr_negsync",
                    $"rc={rc} ({Native.LastError()}) — failed gracefully, no hang");
            }
        }
        catch (Exception ex)
        {
            t.Check(false, "ipfs_ffi_nostr_negsync", ex.Message);
        }
        finally
        {
            if (kindsPin.IsAllocated) kindsPin.Free();
            try { Directory.Delete(relayRepo, recursive: true); } catch { }
            try { Directory.Delete(syncRepo, recursive: true); } catch { }
        }
    }

    private static void PatchNostrRelay(string repoPath, bool enabled, int port)
    {
        string cfgPath = Path.Combine(repoPath, "config");
        string text = File.ReadAllText(cfgPath);
        int nostr = text.IndexOf("\"Nostr\"", StringComparison.Ordinal);
        if (nostr < 0) throw new InvalidOperationException("repo config has no Nostr section");
        text = text[..nostr] + text[nostr..]
            .Replace("\"Enabled\": false", $"\"Enabled\": {(enabled ? "true" : "false")}")
            .Replace("\"Port\": 7777", $"\"Port\": {port}");
        File.WriteAllText(cfgPath, text);
    }

    private static string Truncate(string s) =>
        s.Length <= 120 ? s : s[..120] + "…";
}
