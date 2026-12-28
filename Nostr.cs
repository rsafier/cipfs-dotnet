namespace Cipfs;

/// <summary>DM encryption version: NIP-04 (kind 4) or NIP-44 (kind 44).</summary>
public enum DmKind
{
    Nip04 = 4,
    Nip44 = 44,
}

/// <summary>
/// Productized facade over the nostr FFI surface. All keys are 64-hex
/// secp256k1. Failed calls throw IpfsException; RelayQuery returns null on
/// dial/write failure (documented NULL contract) instead of throwing.
/// </summary>
public static class Nostr
{
    public static string GenerateKey() =>
        Take("ipfs_ffi_nostr_generate_key", Native.ipfs_ffi_nostr_generate_key());

    public static string GetPublicKey(string secretKeyHex) =>
        Take("ipfs_ffi_nostr_get_public_key", Native.ipfs_ffi_nostr_get_public_key(secretKeyHex));

    /// <summary>Signs an event; returns the signed event JSON.</summary>
    public static string SignEvent(string secretKeyHex, string content, int kind) =>
        Take("ipfs_ffi_nostr_event_sign", Native.ipfs_ffi_nostr_event_sign(secretKeyHex, content, kind));

    /// <summary>Signs with tags attached (shape: [["t","x"],["r","url"]]).</summary>
    public static string SignNote(string secretKeyHex, string content, int kind, IReadOnlyList<string[]> tags) =>
        Take("ipfs_ffi_nostr_note", Native.ipfs_ffi_nostr_note(secretKeyHex, content, kind, TagsToJson(tags)));

    /// <summary>Verifies a signed event JSON; false when invalid or unparseable.</summary>
    public static bool VerifyEvent(string eventJson) =>
        Native.ipfs_ffi_nostr_event_verify(eventJson) == 1;

    /// <summary>Verifies a PIP seal (kind 39081) against a JSON array of attestation
    /// events. membersJson: JSON array of 64-hex pubkeys or null to skip the
    /// membership check. Returns the native result JSON
    /// {"valid","attest_count","distinct","quorum","satisfied","seal_pubkey","reason"}.</summary>
    public static string PipSealVerify(string sealJson, string attestEventsJson, string? membersJson, int quorum) =>
        Take("ipfs_ffi_nostr_pip_seal_verify",
            Native.ipfs_ffi_nostr_pip_seal_verify(sealJson, attestEventsJson, membersJson, quorum));

    /// <summary>Signs a PIP membership join (kind 39082) listing the member set
    /// for rootId; returns the signed event JSON.</summary>
    public static string PipJoin(string sk, string rootId, string membersJson) =>
        Take("ipfs_ffi_nostr_pip_join", Native.ipfs_ffi_nostr_pip_join(sk, rootId, membersJson));

    public static string DmEncrypt(string secretKeyHex, string peerHex, string plaintext, DmKind kind) =>
        Take("ipfs_ffi_nostr_dm_encrypt",
            Native.ipfs_ffi_nostr_dm_encrypt(secretKeyHex, peerHex, plaintext, (long)kind));

    public static string DmDecrypt(string secretKeyHex, string peerHex, string payload, DmKind kind) =>
        Take("ipfs_ffi_nostr_dm_decrypt",
            Native.ipfs_ffi_nostr_dm_decrypt(secretKeyHex, peerHex, payload, (long)kind));

    /// <summary>NIP-59: wraps text into a kind-14 rumor; returns the signed kind-1059 wrap JSON.</summary>
    public static string GiftwrapSend(string secretKeyHex, string toHex, string text) =>
        Take("ipfs_ffi_nostr_giftwrap_send", Native.ipfs_ffi_nostr_giftwrap_send(secretKeyHex, toHex, text));

    /// <summary>Unwraps a kind-1059 wrap JSON into the inner rumor JSON.</summary>
    public static string GiftwrapRecv(string secretKeyHex, string wrapJson) =>
        Take("ipfs_ffi_nostr_giftwrap_recv", Native.ipfs_ffi_nostr_giftwrap_recv(secretKeyHex, wrapJson));

    /// <summary>Publishes a signed event JSON to one relay; throws on failure.</summary>
    public static void RelayPublish(string relayUrl, string signedEventJson)
    {
        long rc = Native.ipfs_ffi_nostr_relay_publish(relayUrl, signedEventJson);
        if (rc != 0) throw new IpfsException("ipfs_ffi_nostr_relay_publish", rc);
    }

    /// <summary>Blocking REQ; returns the JSON array string, or null on dial/write failure.</summary>
    public static string? RelayQuery(string relayUrl, string filterJson, int timeoutSecs)
    {
        IntPtr r = Native.ipfs_ffi_nostr_relay_query(relayUrl, filterJson, timeoutSecs);
        return r == IntPtr.Zero ? null : Native.TakeString(r);
    }

    private static string Take(string symbol, IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) throw new IpfsException(symbol, -1);
        return Native.TakeString(ptr);
    }

    private static string TagsToJson(IReadOnlyList<string[]> tags)
    {
        var sb = new System.Text.StringBuilder("[");
        for (int i = 0; i < tags.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[');
            for (int j = 0; j < tags[i].Length; j++)
            {
                if (j > 0) sb.Append(',');
                sb.Append(Escape(tags[i][j]));
            }
            sb.Append(']');
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string Escape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}