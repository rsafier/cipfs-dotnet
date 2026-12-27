using System.Security.Cryptography;
using System.Text;

namespace Cipfs;

/// <summary>
/// Fleet layer: dark-init config surgery, AES-GCM envelope round-trips and
/// encrypted publish/fetch through a started node.
///
/// Node count is kept to the suite's budget: this runs one dark node on a
/// fresh repo (offline), mirroring skiff's Fleet.OpenDark.
/// </summary>
public static class FleetTests
{
    public static void Run(TestRunner t)
    {
        t.Section("fleet: dark config, AES envelope, encrypted round-trip");

        string repo = Path.Combine(Path.GetTempPath(), "cipfs-fleet-" + Guid.NewGuid().ToString("N"));
        try
        {
            var fleet = new FleetConfig
            {
                Topic = "cipfs/test",
                AesKeyHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            };

            // 1) Fresh repo comes up dark from birth.
            Node node = Fleet.OpenDark(repo, fleet, online: false);
            t.Check(node.RepoPath == Path.GetFullPath(repo), "ipfs_ffi_init_repo_with_config",
                $"repo at {repo}");
            string config = File.ReadAllText(Path.Combine(repo, "config"));
            t.Check(config.Contains("\"Bootstrap\": []") || config.Contains("\"Bootstrap\":[]"),
                "ipfs_ffi_init_repo_with_config", $"bootstrap empty: {ContainsSnippet(config, "\"Bootstrap\"")}");
            t.Check(!config.Contains("\"MDNS\": {\"Enabled\": true"), "ipfs_ffi_init_repo_with_config",
                "mDNS off in fresh dark config");

            // 2) AES-GCM envelope round-trips.
            byte[] key = Fleet.KeyFromHex(fleet.AesKeyHex!);
            byte[] plain = Encoding.UTF8.GetBytes("fleet secret payload 123");
            byte[] env = Fleet.Encrypt(plain, key);
            t.Check(env.Length == plain.Length + 28, "ipfs_ffi_unixfs_add_bytes",
                $"envelope = iv(12)+ct+tag(16): {env.Length} bytes");
            byte[] back = Fleet.Decrypt(env, key);
            t.Check(back.AsSpan().SequenceEqual(plain), "ipfs_ffi_unixfs_cat", "AES-GCM round-trip");

            // 3) Encrypted publish + decrypted fetch through the node.
            string cid = Fleet.PublishEncrypted(node, plain, fleet);
            t.Check(cid.Length > 0, "ipfs_ffi_unixfs_add_bytes", $"cid {cid}");
            byte[] stored = node.CatUnixfs(cid);
            t.Check(!stored.AsSpan().SequenceEqual(plain), "ipfs_ffi_unixfs_cat",
                "stored bytes are ciphertext, not plaintext");
            byte[] fetched = Fleet.FetchDecrypted(node, cid, fleet);
            t.Check(fetched.AsSpan().SequenceEqual(plain), "ipfs_ffi_unixfs_cat",
                "FetchDecrypted returns the plaintext");

            // 4) Config file round-trip.
            string cfgPath = Path.Combine(Path.GetTempPath(), "cipfs-fleet-cfg-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                fleet.Save(cfgPath);
                FleetConfig loaded = FleetConfig.Load(cfgPath);
                t.Check(loaded.Topic == fleet.Topic && loaded.AesKeyHex == fleet.AesKeyHex,
                    "ipfs_ffi_last_error", "FleetConfig Save/Load round-trip");
            }
            finally { try { File.Delete(cfgPath); } catch { } }

            node.Dispose();
        }
        catch (Exception ex)
        {
            t.Check(false, "ipfs_ffi_last_error", "FleetTests threw: " + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(repo)) Directory.Delete(repo, recursive: true); } catch { }
        }
    }

    private static string ContainsSnippet(string text, string needle)
    {
        int i = text.IndexOf(needle);
        return i < 0 ? "(absent)" : text[i..Math.Min(text.Length, i + 40)];
    }
}
