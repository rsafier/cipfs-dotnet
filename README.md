<p align="center">
  <img src="assets/cipfs-logo-512.png" alt="Cipfs — the letter C formed by glowing hexagonal mesh nodes" width="160" />
</p>

# Cipfs — C# Native AOT bindings for c-ipfs

`Cipfs` (NuGet-id clean) is the C# counterpart of [c-ipfs]: a tiny
drop-in surface over the fat static archive — in-process IPFS node,
Nostr, libp2p host and git, no daemon, no HTTP.

Consumes the prebuilt fat static archive `libipfs.a` (release assets
`libipfs_0.6.11_linux_arm64.tar.gz` and `libipfs_0.6.11_darwin_arm64.tar.gz`)
**directly** from a Native AOT executable — no dylib, no daemon, no HTTP.
The csproj picks the right archive and link line for the host (`linux-arm64`
or `osx-arm64`) via `$([MSBuild]::IsOSPlatform(...))`; override with
`-p:IpfsRid=...`. All **64** exported
`ipfs_ffi_*` symbols are bound (`Native.cs`) and exercised by the suite.

## Productized API

Use the friendly surface; `Native.cs` stays the internal P/Invoke layer.
Failed calls throw `IpfsException` (symbol + rc + native `last_error`).

```csharp
using Cipfs;

// repo + node (typed config; Swarm is an array; [] bootstraps skip DNS)
Node.InitRepoWithConfig("~/myrepo", new NodeConfig
{
    Addresses = new() { Swarm = ["/ip4/127.0.0.1/tcp/0"], Api = "/ip4/127.0.0.1/tcp/0" },
});
using Node node = Node.Start("~/myrepo", online: true);

string peerId   = node.PeerId;                    // 12D3KooW…
NodeIdentity id = node.Identity;                  // parsed {"id","public_key"}
string cid      = node.AddUnixfs(File.ReadAllBytes("photo.bin"));
byte[]  data    = node.CatUnixfs(cid);            // round-trips exactly
string body     = node.RunCommand("id");          // argv WITHOUT leading "ipfs"
string apiAddr  = node.StartApi();                // bound multiaddr string

// pubsub (local subscribers hear their own publishes, kubo semantics)
using Subscription sub = node.Subscribe("updates");
node.Publish("updates", "hello"u8.ToArray());
Message? msg = sub.Next(TimeSpan.FromSeconds(5));   // null on timeout

// nostr / git / standalone host / diagnostics
string sk  = Nostr.GenerateKey();                 // 64-hex secp256k1
string ev  = Nostr.SignEvent(sk, "hello", 1);
bool  ok   = Nostr.VerifyEvent(ev);               // false on tamper/garbage
string? rq = Nostr.RelayQuery(relay, filter, 10); // null on dial failure
Git.Init("/tmp/r");
using GitRepo repo = Git.Open("/tmp/r");          // Head = commit sha
using Libp2pHost host = Libp2pHost.Create();

// watch a folder, store changes, keep its IPNS name fresh
using var sync = new FolderSync(node, ipnsName: peerId);
sync.OnEvent += ev => Console.WriteLine(ev.ToKuboJson());   // {"Name","Hash","Size"}
sync.Sync("~/notes");

// mesh tooling over the wire
int lines = MeshTools.LogGossip(node, "logs", File.ReadLines("app.log"));
long? rt = MeshTools.PubsubRoundTrip(node, "ping", "hi"u8.ToArray(), TimeSpan.FromSeconds(5));
var (addMs, catMs) = MeshTools.AddCatLatency(node, File.ReadAllBytes("blob.bin"));

// trusted fleet: dark swarm + encrypt-before-add + announce
var fleet = FleetConfig.Load();                   // ~/.config/cipfs/fleet.json
using Node dark = Fleet.OpenDark("~/fleetrepo", fleet);
string secretCid = Fleet.PublishEncrypted(dark, File.ReadAllBytes("plan.pdf"), fleet);
byte[] plan = Fleet.FetchDecrypted(dark, secretCid, fleet);
Fleet.Announce(dark, secretCid, fleet, "quarterly plan");   // pubsub + nostr 30078

// Tier-2 surface (pin, nostr relay/store/crawl, asmap, observedAddrs)
node.PinAdd("/ipfs/" + cid);                                   // pinset add
bool relayUp = node.NostrRelayStart();                          // needs Nostr.Relay in config
Node.NostrStoreExport(repoPath, "events.car");                  // store -> CAR
Node.NostrStoreImport(repoPath2, "events.car");                 // CAR -> store
var (stored, total) = Node.NostrCrawl(repoPath, workers: 4);    // relay harvest
Node.AsmapExport(repoPath, "prefixes.csv", "swarm.raw");        // kubo asmap raw block
IReadOnlyList<string> seen = node.ObservedAddrs;                // DCUtR observedAddr

Console.WriteLine(Diag.Version);              // C library version, e.g. "0.6.7" (static, never freed)
```

## The trio (Cipfs.csproj)

1. `<DirectPInvoke Include="ipfs" />` — tells the AOT compiler these
   P/Invokes resolve at native link time.
2. `<NativeLibrary Include="native/libipfs.$(IpfsRid).a" />` — the archive
   for the host RID (`native/libipfs.linux-arm64.a` /
   `native/libipfs.osx-arm64.a`).
3. `<LinkerArg .../>` — transitive deps from `docs/EMBEDDING.md`'s link
   line: `-Wl,--no-as-needed -lpthread -lresolv -lm -lcurl -lz` plus the C++
   runtime (`-lstdc++` on Linux, `-lc++` +
   `-framework SystemConfiguration -framework CoreFoundation` on macOS).
   `-Wl,--no-as-needed` is required on Linux: the shared deps sit before
   `libipfs.a` on the AOT link line, so the default as-needed would drop them
   and leave `libipfs.a`'s curl/z/C++ refs unresolved.
   BoringSSL is merged INTO the archive (verified: 1047 defined
   `EVP_/CRYPTO_/SSL_` symbols), so **no** `-lssl/-lcrypto`.

## Run

    dotnet publish -c Release
    ./bin/Release/net11.0/<rid>/publish/Cipfs   # rid = linux-arm64 | osx-arm64

The runner prints per-check results and a final coverage matrix over all
64 symbols (worst status wins: FAIL > PASS > SKIP), plus an ownership
ledger (`free_string` / `free_buffer` / `last_error` reads).
Latest run: **154 pass / 0 fail / 0 skip, 64/64 symbols exercised**
(+71 `free_string`, +9 `free_buffer`, +11 `last_error` reads).

## Layout

| File | Role |
|---|---|
| `Native.cs` | All 64 `[LibraryImport]` bindings + `TakeString` / `TakeBuffer` / `LastError` ownership helpers |
| `Node.cs` | **Public API**: node wrapper (identity, addresses, unixfs/block, commands, connect, serving, pubsub) |
| `Subscription.cs` | Pubsub subscription wrapper (`Next(timeout)` → `Message?`) |
| `NodeConfig.cs` | Typed embedder config + AOT source-gen JSON context |
| `Nostr.cs` | Nostr facade (keys, sign/verify, notes+tags, DMs, gift-wrap, relay) |
| `Git.cs` | Git facade + `GitRepo` handle (Head, dispose) |
| `Libp2pHost.cs` | Standalone libp2p host wrapper |
| `Diag.cs` | Version / last_error / `bw_totals` / log drain |
| `IpfsException.cs` | Failure type carrying symbol + rc + last_error |
| `TestRunner.cs` | Section/Check/Skip framework + coverage matrix |
| `Program.cs` | Orchestrator + `AllSymbols` (nm-verified against ffi.h) |
| `Tests/NostrTests.cs` | Raw-binding nostr: sign/verify (+ tamper negative), DMs, gift-wrap, live relay publish/REQ |
| `Tests/NodeTests.cs` | Raw-binding repo/node: 3× init variants, offline lifecycle, unixfs+block, progress cb, commands, logs |
| `Tests/HostServingTests.cs` | Raw-binding host/serving/pubsub: HTTP API+gateway, wire gossipsub mesh on fixed ports 45111/45112 |
| `Tests/GitTests.cs` | Raw-binding git: init/open/head/free, non-repo error path, anonymous https clone |
| `Tests/ApiTests.cs` | **Productized-API smoke suite** (every facade round-trip + error contracts) |
| `Fleet.cs` | Trusted-fleet layer: `FleetConfig` (AOT JSON), `Fleet.OpenDark` (dark swarm init/config surgery), AES-GCM `Encrypt`/`Decrypt`, `PublishEncrypted`/`FetchDecrypted`, `Announce` (gossipsub + nostr kind 30078) |
| `Tests/FleetTests.cs` | Fleet checks: dark init config, AES envelope round-trip, ciphertext-on-disk + decrypted fetch, config Save/Load |
| `Tests/Tier2Tests.cs` | Tier-2 FFI: pin_add round-trip via `pin ls`, nostr relay start (disabled + enabled), store export/import CAR round-trip, relay crawl + asmap export, DCUtR observedAddrs |
| `Watcher.cs` | Kubo-semantics directory watcher (recursive FSW + debounce, optional per-file CID store, kubo-shaped `{"Name","Hash","Size"}` events) |
| `FolderSync.cs` | Folder sync: watch → unixfs add → pin → optional IPNS republish at the freshest tree |
| `MeshTools.cs` | Mesh tooling: log-gossip pipe/read-back, connect / pubsub round-trip / add-cat latency |
| `Tests/WatchSyncTests.cs` | Watcher events + stored CIDs, FolderSync pin round-trip, mesh latency helpers |

## Ownership rules

- **Static** `const char*` (`version`, `last_error`): take as `IntPtr` +
  `Marshal.PtrToStringUTF8`; **never free** (the `LPUTF8Str` return
  marshaller `free()`s, which aborts on string literals).
- **Malloc'd** `char*` (everything else): `Native.TakeString` →
  `ipfs_ffi_free_string`.
- **Binary** `uint8_t**` (`unixfs_cat`, `block_get`, `pubsub_next`):
  `Native.TakeBuffer` → `ipfs_ffi_free_buffer`.

## Gotchas proven the hard way

- **`LPUTF8Str` on `const char*` returns aborts** — free-on-a-literal →
  SIGABRT. Hence the `IntPtr` + copy pattern above.
- **`event_verify` recomputes the id** (`ipfs_nostr_event_commit` sha256s
  the canonical serialization and overwrites `ev->id`), so tampering the
  `"id"` field is ignored — tamper `created_at` to break the signature.
- **`bound_swarm_port` is never assigned** in the library: the `/tcp/0` →
  ephemeral substitution in `node_listening_addrs` is dead code. Wire
  meshes need **fixed** swarm ports (harness uses 45111/45112).
- **`init_repo_with_config`**: `Addresses.Swarm` must be an **array**;
  `node_add_static` must be registered **before** `node_start_gateway`
  (the listener snapshots staticDirs when built).
- **NIP-04 decrypt peer = sender's *public* key** (passing the sender's
  secret key silently fails the ECDH).
- **`node_id` returns JSON** `{"id":…,"public_key":…}`; `git_repo_head`
  returns the commit sha via spawned `git rev-parse HEAD`; `git_open`
  validates nothing — a non-repo path still yields a handle and the
  failure surfaces at `head`.
- **`run_command_on_node` argv carries the command WITHOUT the leading
  `"ipfs"` token**; `repo_path` is ignored.
- **Relay dials are transient**: damus 503'd a ws upgrade once, then
  accepted; the REQ dial failed once and needed retries.
- **strfry >=0.9.6 needs a 5-element NEG-OPEN**: the wire frame is
  `["NEG-OPEN", subid, filter|filter-event-id, idSize, initial]` — a
  4-element array is rejected with *"negentropy query missing elements"*
  and `idSize` must be in `[8,32]`. We send `idSize = 32` (our negentropy
  ids are 32 bytes). Older strfry / our embedded relay tolerate the extra
  element; verified end-to-end against `wss://nostr-01.yakihonne.com`
  (strfry 0.9.6-8): announce → negsync (rc=0) → resolve round-trips.
- **stdout pollution is real**: node init prints through buffered C
  stdio and can surface *after* all .NET output at exit.
- `ld` warns the archive was built for macOS 26 vs the SDK's 14.0
  deployment target — cosmetic on a 26 machine.