using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization;

namespace Cipfs;

/// <summary>
/// Trusted-fleet configuration for a dark IPFS node: no public bootstrap,
/// no mDNS, only explicitly dialed peers. Content privacy is encrypt-before-
/// add (AES-GCM), so a CID in the datastore is ciphertext even if a peer
/// outside the fleet ever sees the block.
///
/// File: ~/.config/cipfs/fleet.json (or an explicit path).
///   {
///     "peers":    ["12D3KooW…", "/ip4/10.0.0.2/tcp/4001/p2p/12D3KooW…"],
///     "relay":    "wss://relay.example",        (optional, nostr announce)
///     "topic":    "cipfs/fleet",                (pubsub announce topic)
///     "aesKey":   "&lt;64 hex chars&gt;"              (fleet content key)
///   }
/// </summary>
public sealed class FleetConfig
{
    [JsonPropertyName("peers")]
    public List<string> Peers { get; set; } = [];

    [JsonPropertyName("relay")]
    public string? Relay { get; set; }

    [JsonPropertyName("topic")]
    public string Topic { get; set; } = "cipfs/fleet";

    [JsonPropertyName("aesKey")]
    public string? AesKeyHex { get; set; }

    /// <summary>Default config file: ~/.config/cipfs/fleet.json.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     ".config", "cipfs", "fleet.json");

    public static FleetConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return new FleetConfig();
        FleetConfig? cfg = JsonSerializer.Deserialize(File.ReadAllText(path),
            FleetJsonContext.Default.FleetConfig);
        return cfg ?? new FleetConfig();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, FleetJsonContext.Default.FleetConfig));
    }

    /// <summary>Config JSON for init_repo_with_config: dark from birth
    /// (empty bootstrap list, mDNS off).</summary>
    internal string DarkInitJson() =>
        """{"Bootstrap":[],"Discovery":{"MDNS":{"Enabled":false}}}""";
}

/// <summary>
/// Dark-swarm helpers over a Node: fleet-dialled repos, encrypt-before-add
/// (AES-GCM envelope), and CID announcements over gossipsub + nostr.
/// </summary>
public static class Fleet
{
    /// <summary>
    /// Start a dark node on repoPath: private bootstrap list, mDNS off, and
    /// every fleet peer dialed (multiaddr or bare peer id, best effort).
    /// A fresh repo is initialized dark from birth; an existing repo's config
    /// gets the dark flags patched in textually. The caller owns Dispose.
    /// </summary>
    public static Node OpenDark(string repoPath, FleetConfig fleet, bool online = true)
    {
        repoPath = Path.GetFullPath(repoPath.StartsWith("~/")
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), repoPath[2..])
            : repoPath);

        bool fresh = !File.Exists(Path.Combine(repoPath, "config"));
        if (fresh)
        {
            long rc = Native.ipfs_ffi_init_repo_with_config(repoPath, fleet.DarkInitJson());
            if (rc != 0) throw new IpfsException("ipfs_ffi_init_repo_with_config", rc);
        }
        else
            PatchDarkConfig(Path.Combine(repoPath, "config"));

        Node node = Node.Start(repoPath, online);
        foreach (string peer in fleet.Peers)
        {
            // node_connect accepts a full multiaddr or a bare peer id; a peer
            // that is down must not abort the fleet open, so rc is ignored.
            Native.ipfs_ffi_node_connect(node.Handle, peer);
        }
        return node;
    }

    /// <summary>
    /// Rewrite an existing config so Bootstrap is empty and mDNS off. Pure text
    /// surgery: re-serializing the JSON (even via System.Text.Json) breaks the
    /// native fs_repo config reader ("identity mismatch").
    /// </summary>
    private static void PatchDarkConfig(string configPath)
    {
        string text = File.ReadAllText(configPath);
        // Bootstrap: [ ... ]  ->  []
        int b = text.IndexOf("\"Bootstrap\"");
        if (b >= 0)
        {
            int ob = text.IndexOf('[', b);
            int cb = ob >= 0 ? text.IndexOf(']', ob) : -1;
            if (ob >= 0 && cb > ob) text = text[..ob] + "[]" + text[(cb + 1)..];
        }
        // "MDNS": { "Enabled": true  ->  false
        int m = text.IndexOf("\"MDNS\"");
        if (m >= 0)
        {
            int e = text.IndexOf("\"Enabled\"", m);
            if (e >= 0)
            {
                int colon = text.IndexOf(':', e);
                int t = colon >= 0 ? text.IndexOf("true", colon) : -1;
                if (t >= 0 && t - colon < 16) text = text[..t] + "false" + text[(t + 4)..];
            }
        }
        File.WriteAllText(configPath, text);
    }

    // --- encrypt-before-add ------------------------------------------------------

    /// <summary>AES-GCM envelope: iv(12) || ciphertext || tag(16). Key is raw bytes.</summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] key)
    {
        byte[] iv = RandomNumberGenerator.GetBytes(12);
        byte[] ct = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(iv, plaintext, ct, tag);
        byte[] outp = new byte[12 + ct.Length + 16];
        iv.CopyTo(outp, 0); ct.CopyTo(outp, 12); tag.CopyTo(outp, 12 + ct.Length);
        return outp;
    }

    public static byte[] Decrypt(byte[] envelope, byte[] key)
    {
        byte[] iv = envelope[0..12];
        int ctLen = envelope.Length - 28;
        byte[] ct = envelope[12..(12 + ctLen)];
        byte[] tag = envelope[(12 + ctLen)..];
        byte[] pt = new byte[ctLen];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(iv, ct, tag, pt);
        return pt;
    }

    public static byte[] KeyFromHex(string hex)
    {
        hex = hex.Trim();
        if (hex.Length != 64) throw new ArgumentException("fleet aesKey must be 64 hex chars (32 bytes)");
        return Convert.FromHexString(hex);
    }

    /// <summary>Encrypt (when a key is configured) then unixfs add. Returns the CID of the stored bytes.</summary>
    public static string PublishEncrypted(Node node, byte[] data, FleetConfig fleet)
    {
        byte[] payload = fleet.AesKeyHex is { } k ? Encrypt(data, KeyFromHex(k)) : data;
        return node.AddUnixfs(payload);
    }

    /// <summary>Cat a CID and decrypt if it is a fleet envelope. Plaintext blocks
    /// pass through (a failed decrypt returns the raw bytes); prefer tracking
    /// ciphertext CIDs explicitly.</summary>
    public static byte[] FetchDecrypted(Node node, string cid, FleetConfig fleet)
    {
        byte[] raw = node.CatUnixfs(cid);
        if (fleet.AesKeyHex is { } k && raw.Length > 28)
        {
            try { return Decrypt(raw, KeyFromHex(k)); }
            catch (CryptographicException) { return raw; }   // stored in the clear
        }
        return raw;
    }

    // --- announce -----------------------------------------------------------------

    /// <summary>
    /// Announce a CID on the fleet pubsub topic and (when a relay is set) as a
    /// signed nostr replaceable event (kind 30078, d-tagged). Signing needs a
    /// nostr secret key file (&lt;nostrSkPath&gt;, 64 hex); created on first use.
    /// Returns the pubsub payload byte count.
    /// </summary>
    public static unsafe int Announce(Node node, string cid, FleetConfig fleet,
                                      string? extra = null, string? nostrSkPath = null)
    {
        var msg = new JsonObject
        {
            ["cid"] = cid,
            ["peer"] = node.PeerId,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        if (extra is not null) msg["note"] = extra;
        byte[] payload = Encoding.UTF8.GetBytes(msg.ToJsonString());

        node.Publish(fleet.Topic, payload);
        int n = payload.Length;

        string? sk = LoadOrCreateNostrSk(nostrSkPath);
        if (sk is not null && fleet.Relay is { } relay)
        {
            IntPtr ev = Native.ipfs_ffi_nostr_note(sk, msg.ToJsonString(), 30078,
                $$"""[["d","cipfs-fleet"],["t","{{fleet.Topic}}"]]""");
            string? evJson = Native.TakeString(ev);
            if (evJson is not null)
                Native.ipfs_ffi_nostr_relay_publish(relay, evJson);
        }
        return n;
    }

    /// <summary>Default nostr secret key path: ~/.config/cipfs/nostr-sk.</summary>
    public static string DefaultNostrSkPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     ".config", "cipfs", "nostr-sk");

    private static string? LoadOrCreateNostrSk(string? path)
    {
        try
        {
            path ??= DefaultNostrSkPath;
            if (File.Exists(path)) return File.ReadAllText(path).Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            IntPtr sk = Native.ipfs_ffi_nostr_generate_key();
            string? s = Native.TakeString(sk);
            if (s is null) return null;
            File.WriteAllText(path, s.Trim());
            return s.Trim();
        }
        catch { return null; }
    }
}

/// <summary>AOT-safe serialization for FleetConfig (source-generated, no reflection).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FleetConfig))]
internal partial class FleetJsonContext : JsonSerializerContext
{
}
