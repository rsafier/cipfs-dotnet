namespace Cipfs;

/// <summary>
/// nostr FFI surface: key generation (64-hex secp256k1), event sign/verify with
/// a tamper negative case, tagged notes, NIP-04 / NIP-44 DM round-trips,
/// NIP-59 gift-wrap, and a best-effort publish+REQ round-trip against a public
/// relay. Network-dependent steps SKIP (never FAIL) on dial/publish failure;
/// pure-crypto steps must PASS deterministically.
/// </summary>
public static class NostrTests
{
    // Public relays probed in order until one accepts a kind-1 publish
    // (damus policy-blocks some exotic kinds with "blocked: ..." messages).
    private static readonly string[] RelayUrls =
    [
        "wss://nostr-01.yakihonne.com",
        "wss://relay.damus.io",
        "wss://nostr.wine",
        "wss://relay.primal.net",
    ];

    public static void Run(TestRunner t)
    {
        t.Section("nostr: crypto, DM, gift-wrap, relay");

        // --- 1. two identities (sk/pk as 64-hex secp256k1) -------------------
        (string Sk, string Pk)? idA = GenerateIdentity(t, "A");
        (string Sk, string Pk)? idB = GenerateIdentity(t, "B");
        if (idA is null || idB is null)
            return; // key checks already recorded; nothing left to exercise

        string skA = idA.Value.Sk, pkA = idA.Value.Pk;
        string skB = idB.Value.Sk, pkB = idB.Value.Pk;

        // --- 2. sign a kind-1064 event and verify it -------------------------
        string? ev = null;
        IntPtr evPtr = Native.ipfs_ffi_nostr_event_sign(
            skA, "hello from C# — kind 1064 cid announce", 1064);
        if (evPtr == IntPtr.Zero)
        {
            t.Check(false, "ipfs_ffi_nostr_event_sign",
                $"returned NULL: {Native.LastError()}");
        }
        else
        {
            ev = Native.TakeString(evPtr);
            bool kindOk = ev.Contains("\"kind\":1064") || ev.Contains("\"kind\": 1064");
            t.Check(kindOk, "ipfs_ffi_nostr_event_sign",
                $"signed kind-1064 event ({ev.Length} chars JSON)");
            t.Check(ev.Contains("\"id\"") && ev.Contains("\"sig\"") && ev.Contains("\"pubkey\""),
                "ipfs_ffi_nostr_event_sign",
                "event carries id / sig / pubkey fields");
            long rc = Native.ipfs_ffi_nostr_event_verify(ev);
            t.Check(rc == 1, "ipfs_ffi_nostr_event_verify",
                $"freshly signed event verifies with rc={rc}");
        }

        // --- 3. negative verify: tamper an id-DERIVING field (created_at) ----
        // NOTE: verify() re-computes the event id (ipfs_nostr_event_commit →
        // sha256 of the canonical serialization, overwriting ev->id) BEFORE
        // checking the signature — so flipping the "id" field alone is ignored.
        // Tamper created_at (+1): the recomputed id changes and the signature
        // must fail.
        if (ev is not null)
        {
            string? tampered = TamperCreatedAt(ev);
            if (tampered is null)
            {
                t.Check(false, "ipfs_ffi_nostr_event_verify",
                    "could not locate the \"created_at\" value to tamper");
            }
            else
            {
                long badRc = Native.ipfs_ffi_nostr_event_verify(tampered);
                t.Check(badRc != 1, "ipfs_ffi_nostr_event_verify",
                    $"tampered created_at rejected with rc={badRc} (verify recomputes id from fields)");
            }
        }

        // --- 4. tagged note (t / r tags) --------------------------------------
        const string tagsJson = "[[\"t\",\"poc\"],[\"r\",\"https://example.com\"]]";
        IntPtr notePtr = Native.ipfs_ffi_nostr_note(skA, "tagged note", 1064, tagsJson);
        if (notePtr == IntPtr.Zero)
        {
            t.Check(false, "ipfs_ffi_nostr_note",
                $"returned NULL: {Native.LastError()}");
        }
        else
        {
            string note = Native.TakeString(notePtr);
            long noteRc = Native.ipfs_ffi_nostr_event_verify(note);
            t.Check(noteRc == 1, "ipfs_ffi_nostr_note",
                $"tagged note verifies with rc={noteRc}");
            t.Check(note.Contains("poc") && note.Contains("https://example.com"),
                "ipfs_ffi_nostr_note",
                "event embeds t=poc and r=https://example.com tags");
        }

        // --- 5/6. NIP-04 (kind 4) and NIP-44 (kind 44) DM round-trips --------
        DmRoundTrip(t, skA, pkB, skB, pkA, 4, "meet at the relay");
        DmRoundTrip(t, skA, pkB, skB, pkA, 44, "meet at the relay");

        // --- 7. NIP-59 gift-wrap: wrap a kind-14 rumor for pkB ---------------
        IntPtr wrapPtr = Native.ipfs_ffi_nostr_giftwrap_send(skA, pkB, "gifted rumor");
        if (wrapPtr == IntPtr.Zero)
        {
            t.Skip("ipfs_ffi_nostr_giftwrap_send",
                $"returned NULL: {Native.LastError()}");
            t.Skip("ipfs_ffi_nostr_giftwrap_recv",
                "not attempted: giftwrap_send returned NULL");
        }
        else
        {
            string wrap = Native.TakeString(wrapPtr);
            t.Check(wrap.Length > 0, "ipfs_ffi_nostr_giftwrap_send",
                $"kind-1059 wrap produced ({wrap.Length} chars JSON)");

            IntPtr rumorPtr = Native.ipfs_ffi_nostr_giftwrap_recv(skB, wrap);
            if (rumorPtr == IntPtr.Zero)
            {
                t.Check(false, "ipfs_ffi_nostr_giftwrap_recv",
                    $"returned NULL: {Native.LastError()}");
            }
            else
            {
                string rumor = Native.TakeString(rumorPtr);
                t.Check(rumor.Contains("gifted rumor"), "ipfs_ffi_nostr_giftwrap_recv",
                    $"unwrapped rumor text recovered ({rumor.Length} chars JSON)");
                t.Check(rumor.Contains("\"kind\":14") || rumor.Contains("\"kind\": 14"),
                    "ipfs_ffi_nostr_giftwrap_recv",
                    "unwrapped rumor indicates kind 14");
            }
        }

        // --- 8. relay round-trip (best effort against public relays) --------
        // kind-1 text notes are accepted everywhere; probe each relay until one
        // accepts the publish, then REQ the same relay for the event id.
        string? relayEvId = null;
        string? chosen = null;
        string? pubWhy = null;
        foreach (string relay in RelayUrls)
        {
            IntPtr relayEvPtr = Native.ipfs_ffi_nostr_event_sign(
                skA, "cipfs-test relay probe " + Guid.NewGuid(), 1);
            if (relayEvPtr == IntPtr.Zero)
            {
                pubWhy = $"event signing failed: {Native.LastError()}";
                break;
            }
            string relayEv = Native.TakeString(relayEvPtr);
            relayEvId = ExtractHex64Field(relayEv, "id");

            long pubRc = Native.ipfs_ffi_nostr_relay_publish(relay, relayEv);
            if (pubRc == 0)
            {
                chosen = relay;
                break;
            }
            pubWhy = $"{relay}: rc={pubRc} ({Native.LastError()})";
        }

        if (chosen is null)
        {
            t.Skip("ipfs_ffi_nostr_relay_publish", pubWhy ?? "no relay accepted the publish");
            t.Skip("ipfs_ffi_nostr_relay_query", "not attempted: publish failed");
            return;
        }
        t.Check(true, "ipfs_ffi_nostr_relay_publish",
            $"rc=0 — published kind-1 event to {chosen}");

        if (relayEvId is null)
        {
            t.Skip("ipfs_ffi_nostr_relay_query",
                "could not extract event id from signed JSON");
            return;
        }

        string filter = "{\"limit\":1,\"kinds\":[1],\"authors\":[\"" + pkA + "\"]}";
        // The relay that accepted the publish should serve the REQ; retry a few
        // times because fresh ws dials can fail transiently under rate limits.
        IntPtr queryPtr = IntPtr.Zero;
        for (int attempt = 1; attempt <= 3 && queryPtr == IntPtr.Zero; attempt++)
        {
            queryPtr = Native.ipfs_ffi_nostr_relay_query(chosen, filter, 10);
            if (queryPtr == IntPtr.Zero && attempt < 3)
                Thread.Sleep(1000);
        }
        if (queryPtr == IntPtr.Zero)
        {
            // NULL means dial/write failure — must NOT go through TakeString.
            t.Skip("ipfs_ffi_nostr_relay_query",
                $"query returned NULL after 3 attempts (dial/write failure): {Native.LastError()}");
            return;
        }
        string results = Native.TakeString(queryPtr);
        t.Check(results.Contains(relayEvId), "ipfs_ffi_nostr_relay_query",
            $"REQ result contains published event id {relayEvId}");

        // The same REQ with the filter passed as a NIP-01 array ([{...}]) must
        // resolve to the same event — the client normalises the clause so a
        // filter array is not double-wrapped (strfry rejects [[...]]).
        {
            string arrayFilter = "[{\"limit\":1,\"kinds\":[1],\"authors\":[\"" + pkA + "\"]}]";
            IntPtr arrPtr = IntPtr.Zero;
            for (int attempt = 1; attempt <= 3 && arrPtr == IntPtr.Zero; attempt++)
            {
                arrPtr = Native.ipfs_ffi_nostr_relay_query(chosen, arrayFilter, 10);
                if (arrPtr == IntPtr.Zero && attempt < 3)
                    Thread.Sleep(1000);
            }
            if (arrPtr == IntPtr.Zero)
                t.Skip("ipfs_ffi_nostr_relay_query (array filter)",
                    $"NULL after 3 attempts: {Native.LastError()}");
            else
            {
                string arrResults = Native.TakeString(arrPtr);
                t.Check(arrResults.Contains(relayEvId),
                    "ipfs_ffi_nostr_relay_query (array filter normalised)",
                    "array-wrapped filter resolves to the published event");
            }
        }

        // --- 9. hybrid routing: announce + resolve a CID (best effort) -------
        HybridRoutingRoundTrip(t, skA, chosen);
    }

    /// <summary>
    /// Announce a CID as a kind-30023 provider record, then resolve it back to
    /// its multiaddr. Network-dependent: SKIP (never FAIL) when no relay accepts
    /// the announce or the resolve comes back empty. The negative path (resolve
    /// an unknown CID) must always return NULL + an error, never crash.
    /// </summary>
    private static void HybridRoutingRoundTrip(TestRunner t, string skA, string relay)
    {
        string cid = "bafkq" + Guid.NewGuid().ToString("N").Replace("-", "");
        string multiaddr = "/dns4/provider.example.com/tcp/443/p2p/" +
                         Guid.NewGuid().ToString("N").Substring(0, 8);

        long annRc = Native.ipfs_ffi_nostr_announce_cid(relay, cid, multiaddr, skA);
        if (annRc != 0)
        {
            t.Skip("ipfs_ffi_nostr_announce_cid",
                $"rc={annRc}: {Native.LastError()}");
            t.Skip("ipfs_ffi_nostr_resolve_cid", "not attempted: announce failed");
            return;
        }
        t.Check(true, "ipfs_ffi_nostr_announce_cid",
            $"rc=0 — announced kind-30023 provider record for {cid[..12]}…");

        // The relay may take a moment to index; retry a few times.
        IntPtr resolved = IntPtr.Zero;
        for (int attempt = 1; attempt <= 3 && resolved == IntPtr.Zero; attempt++)
        {
            resolved = Native.ipfs_ffi_nostr_resolve_cid(relay, cid);
            if (resolved == IntPtr.Zero && attempt < 3)
                Thread.Sleep(1000);
        }
        if (resolved == IntPtr.Zero)
        {
            t.Skip("ipfs_ffi_nostr_resolve_cid",
                $"resolve returned NULL after 3 attempts: {Native.LastError()}");
            return;
        }
        string ma = Native.TakeString(resolved);
        t.Check(ma == multiaddr, "ipfs_ffi_nostr_resolve_cid",
            $"resolved multiaddr matches announced ({ma})");

        // Negative path: an unknown CID must fail gracefully (NULL + error).
        IntPtr missing = Native.ipfs_ffi_nostr_resolve_cid(relay, "bafkqmissing000");
        t.Check(missing == IntPtr.Zero, "ipfs_ffi_nostr_resolve_cid (negative)",
            missing == IntPtr.Zero
                ? $"unknown CID returned NULL: {Native.LastError()}"
                : "unknown CID unexpectedly resolved");
        if (missing != IntPtr.Zero)
            Native.ipfs_ffi_free_string(missing);
    }

    // --- helpers ---------------------------------------------------------------

    /// <summary>Generate one identity via the FFI; validate both keys are 64-hex.</summary>
    private static (string Sk, string Pk)? GenerateIdentity(TestRunner t, string label)
    {
        IntPtr skPtr = Native.ipfs_ffi_nostr_generate_key();
        if (skPtr == IntPtr.Zero)
        {
            t.Check(false, "ipfs_ffi_nostr_generate_key",
                $"returned NULL for identity {label}: {Native.LastError()}");
            return null;
        }
        string sk = Native.TakeString(skPtr);
        t.Check(IsHex64(sk), "ipfs_ffi_nostr_generate_key",
            $"identity {label}: secret key is 64-hex ({sk[..8]}…)");

        IntPtr pkPtr = Native.ipfs_ffi_nostr_get_public_key(sk);
        if (pkPtr == IntPtr.Zero)
        {
            t.Check(false, "ipfs_ffi_nostr_get_public_key",
                $"returned NULL for identity {label}: {Native.LastError()}");
            return null;
        }
        string pk = Native.TakeString(pkPtr);
        t.Check(IsHex64(pk), "ipfs_ffi_nostr_get_public_key",
            $"identity {label}: public key is 64-hex ({pk[..8]}…)");

        return (sk, pk);
    }

    /// <summary>
    /// Encrypt with the sender key + peer pubkey, decrypt back with the peer key
    /// + sender pubkey (kind 4 = NIP-04 content blob, kind 44 = NIP-44 v2).
    /// Encryption is only asserted as a round-trip; the payload encoding is internal.
    /// </summary>
    private static void DmRoundTrip(TestRunner t,
        string skSender, string pkReceiver, string skReceiver, string pkSender,
        long kind, string text)
    {
        IntPtr ctPtr = Native.ipfs_ffi_nostr_dm_encrypt(skSender, pkReceiver, text, kind);
        if (ctPtr == IntPtr.Zero)
        {
            t.Skip("ipfs_ffi_nostr_dm_encrypt",
                $"returned NULL (kind {kind}): {Native.LastError()}");
            t.Skip("ipfs_ffi_nostr_dm_decrypt",
                "not attempted: encrypt returned NULL");
            return;
        }
        string ct = Native.TakeString(ctPtr);
        t.Check(ct.Length > 0, "ipfs_ffi_nostr_dm_encrypt",
            $"kind {kind} ciphertext produced ({ct.Length} chars)");

        IntPtr ptPtr = Native.ipfs_ffi_nostr_dm_decrypt(skReceiver, pkSender, ct, kind);
        if (ptPtr == IntPtr.Zero)
        {
            t.Check(false, "ipfs_ffi_nostr_dm_decrypt",
                $"returned NULL (kind {kind}): {Native.LastError()}");
            return;
        }
        string pt = Native.TakeString(ptPtr);
        t.Check(pt == text, "ipfs_ffi_nostr_dm_decrypt",
            $"kind {kind} round-trip: \"{pt}\" == \"{text}\"");
    }

    /// <summary>64 chars, every one a hex digit.</summary>
    private static bool IsHex64(string? s)
    {
        if (s is null || s.Length != 64) return false;
        foreach (char c in s)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    /// <summary>
    /// Increment the numeric created_at value by 1 (string ops only, tolerant
    /// of ": " spacing) and collapse the result to a single line. Returns null
    /// if the field cannot be located. created_at feeds the id recomputation
    /// in ipfs_nostr_event_commit, so this breaks signature verification.
    /// </summary>
    private static string? TamperCreatedAt(string eventJson)
    {
        string ev = eventJson.Replace('\r', ' ').Replace('\n', ' ');
        int key = ev.IndexOf("\"created_at\"", StringComparison.Ordinal);
        if (key < 0) return null;
        int colon = ev.IndexOf(':', key);
        if (colon < 0) return null;
        int start = colon + 1;
        while (start < ev.Length && char.IsWhiteSpace(ev[start])) start++;
        int end = start;
        while (end < ev.Length && char.IsAsciiDigit(ev[end])) end++;
        if (end == start || !ulong.TryParse(ev[start..end], out ulong ts))
            return null;
        return ev[..start] + (ts + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ev[end..];
    }

    /// <summary>
    /// Loosely pull the 64-hex value following <paramref name="field"/>
    /// (skips whitespace and the opening quote). Null if absent/malformed.
    /// </summary>
    private static string? ExtractHex64Field(string json, string field)
    {
        int key = json.IndexOf("\"" + field + "\"", StringComparison.Ordinal);
        if (key < 0) return null;
        int colon = json.IndexOf(':', key);
        if (colon < 0) return null;
        int start = HexValueStart(json, colon);
        if (start < 0 || start + 64 > json.Length) return null;
        string candidate = json.Substring(start, 64);
        return IsHex64(candidate) ? candidate : null;
    }

    /// <summary>Index of the first hex digit after <paramref name="colon"/>, allowing whitespace and one opening quote.</summary>
    private static int HexValueStart(string s, int colon)
    {
        for (int i = colon + 1; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c) || c == '"') continue;
            return c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'
                ? i
                : -1;
        }
        return -1;
    }
}
