# AGENTS.md — working on the Cipfs C# bindings

How this repo is laid out, how to build/test it, and the exact steps to cut a
fresh version and push to NuGet. Read this before touching anything.

## What this is

`Cipfs` is the C# Native-AOT binding layer over the **c-ipfs** fat static
archive (`libipfs.a`). There is no daemon and no HTTP: every call is a direct
`[LibraryImport]` P/Invoke into the statically-linked C library. The public
surface (`Node`, `Nostr`, `Git`, `Libp2pHost`, `Fleet`, …) is a thin facade over
the raw bindings in `Native.cs`.

The C library itself lives in a **separate repo** — `c-ipfs`
(https://github.com/rsafier/c-ipfs, upstream RandyMcMillan/c-ipfs). This repo
only vendors the built archives + the public header.

## Layout

| Path | Role |
|---|---|
| `Native.cs` | Every `[LibraryImport]` binding (one per exported `ipfs_ffi_*` symbol) + the `TakeString` / `TakeBuffer` / `TakeStaticString` / `LastError` ownership helpers. |
| `Program.cs` | The test-runner entry point. Holds `AllSymbols.Symbols` — the canonical list of exported symbols the coverage matrix checks against. |
| `Node.cs`, `Nostr.cs`, `Git.cs`, `Libp2pHost.cs`, `Subscription.cs`, `NodeConfig.cs`, `Diag.cs`, `IpfsException.cs` | Public facades. |
| `Fleet.cs`, `MeshTools.cs`, `Watcher.cs`, `FolderSync.cs` | Higher-level tooling. |
| `TestRunner.cs` | Section/Check/Skip framework + the coverage matrix (`t.Coverage(AllSymbols.Symbols)`). |
| `Tests/*.cs` | One file per area; each exposes a `Run(TestRunner t)`. |
| `native/libipfs.linux-arm64.a` | **Committed** fat archive for linux-arm64 (BoringSSL merged in). |
| `native/libipfs.osx-arm64.a` | **Committed** fat archive for osx-arm64. Rebuilt on a Mac — see "Native archives" below. |
| `native/include/ipfs/**` | The vendored public C headers (copied from c-ipfs `include/`). |
| `Cipfs.csproj` | Package metadata (`<Version>`), RID selection, native-archive + linker args. |
| `.nuget-key` | The NuGet API key (gitignored — never commit it). |

## Build & test

The suite is an `Exe` (not xUnit): it runs every check, prints a per-check
result and a final coverage matrix, and exits non-zero on any FAIL.

```bash
# The runtime needs a libipfs.so next to the built exe (the .a is for AOT
# publish; the debug build links dynamically). Drop the shared lib in place:
cp /path/to/libipfs.so bin/Release/net11.0/linux-arm64/libipfs.so

dotnet run -c Release          # runs the whole suite
# expected tail: "64/64 symbols exercised — NNN pass, 0 fail, 0 skip"
```

The coverage matrix is driven by `AllSymbols.Symbols` in `Program.cs`. **Every
exported symbol must appear in that array** or the matrix under-counts. After
adding a binding, append its name there.

`Diag.Version` returns the **C library's** version (baked into `libipfs.a` from
c-ipfs's `VERSION` file at its build time) — it is independent of the NuGet
`<Version>` in `Cipfs.csproj`. They do not have to match.

## Adding a new FFI symbol (the routine)

1. Land the C side in **c-ipfs** first (`ffi/ffi.c` + the decl in
   `include/ipfs/ffi/ffi.h`), rebuild `libipfs.a` / `libipfs.so`.
2. Copy the updated `ffi.h` into `native/include/ipfs/ffi/ffi.h`.
3. Copy the fresh archives into `native/` (see "Native archives").
4. Add the `[LibraryImport]` to `Native.cs` (match the C signature; use
   `out int` for out-params, `IntPtr` for `const int*` arrays you pin with
   `GCHandle`, `IntPtr`/`long` for `int64_t`/`char*` returns per the ownership
   rules below).
5. Add the symbol name to `AllSymbols.Symbols` in `Program.cs`.
6. Add a check in the relevant `Tests/*.cs` (network-dependent steps `Skip`,
   never `Fail`, on dial/publish error; pure-crypto steps must `Pass`).
7. `dotnet run -c Release` → confirm the new symbol shows PASS and the count
   ticked up.

## Native archives

- **linux-arm64**: rebuilt on this (linux-arm64) machine. From the c-ipfs tree,
  union the fresh `.o`s and relink, then strip:
  ```bash
  gcc -shared -o libipfs.so <objs> -Wl,--allow-multiple-definition \
      -Wl,--no-as-needed -lpthread -lresolv -lm -lcurl -lz -lstdc++
  ar rc libipfs.a <objs> && strip --strip-debug -o libipfs.a libipfs.a
  ```
  Verify with `nm libipfs.a | grep -c 'T ipfs_ffi'` (must equal the symbol
  count) before copying into `native/`.
- **osx-arm64**: CANNOT be rebuilt here — it needs a Mac + the macOS toolchain
  (Apple `ld`, `-lc++`, `SystemConfiguration`/`CoreFoundation`). The committed
  `native/libipfs.osx-arm64.a` is rebuilt on a Mac and may lag the linux one;
  that is expected. If you only changed linux-visible behaviour, the osx
  archive can stay as-is for the release (document it in the changelog).

## Cutting a version + NuGet push

The NuGet key lives in `.nuget-key` (gitignored). Push as this identity:

```bash
# 1. bump the version
#    edit <Version>x.y.z</Version> in Cipfs.csproj
#    bump the asset filenames in README.md if the release archives are named
#    after the version (libipfs_<ver>_*.tar.gz)

# 2. make sure the suite is green
cp /path/to/libipfs.so bin/Release/net11.0/linux-arm64/libipfs.so
dotnet run -c Release            # 0 fail, N/N symbols

# 3. commit the C# + vendored native changes
git add -A
git -c user.name="Richard J. Safier" -c user.email="richardj@safier.com" \
    commit -m "release: vX.Y.Z — <what changed>"
git push origin main

# 4. pack + push to NuGet
dotnet pack -c Release           # -> bin/Release/Cipfs.X.Y.Z.nupkg
dotnet nuget push bin/Release/Cipfs.X.Y.Z.nupkg \
    --api-key "$(cat .nuget-key)" --source https://api.nuget.org/v3/index.json
```

`IsPackable` is already `true`; the per-RID archives are packed under
`runtimes/<rid>/native/` so a `PackageReference` consumer links them without
vendoring `native/` themselves.

## Ownership rules (memory)

- **Static `const char*`** (`ipfs_ffi_version`, `ipfs_ffi_last_error`): return
  `IntPtr` + `Marshal.PtrToStringUTF8`; **never free** (the `LPUTF8Str`
  return-marshaller `free()`s, which aborts on string literals).
- **Malloc'd `char*`** (most string returns): `Native.TakeString` →
  `ipfs_ffi_free_string`.
- **Binary `uint8_t**`** (`unixfs_cat`, `block_get`, `pubsub_next`):
  `Native.TakeBuffer` → `ipfs_ffi_free_buffer`.

## Gotchas proven the hard way

- `LPUTF8Str` on a `const char*` return aborts (free-on-a-literal) — use the
  `IntPtr` + copy pattern above.
- `event_verify` recomputes the id (`ipfs_nostr_event_commit` sha256s the
  canonical serialization), so tampering `"id"` is ignored — tamper
  `created_at` to break the signature.
- `bound_swarm_port` is never assigned: `/tcp/0` → ephemeral substitution in
  `node_listening_addrs` is dead code. Wire meshes need **fixed** swarm ports.
- `init_repo_with_config`: `Addresses.Swarm` must be an **array**;
  `node_add_static` must be registered **before** `node_start_gateway`.
- NIP-04 decrypt peer = the sender's **public** key (passing the secret key
  silently fails the ECDH).
- `run_command_on_node` argv carries the command WITHOUT the leading `"ipfs"`
  token; `repo_path` is ignored.
- Relay dials are transient (damus 503s a ws upgrade, then accepts); retry.
- **strfry >=0.9.6 negentropy needs a 5-element NEG-OPEN**: the frame is
  `["NEG-OPEN", subid, filter|filter-event-id, idSize, initial]`. A 4-element
  array is rejected with *"negentropy query missing elements"*; `idSize`
  (`arr[3]`) must be in `[8,32]` or *"idSize out of range"*. We send `idSize=32`
  (negentropy ids are 32 bytes), so the same client drives both our embedded
  relay (`nip01.c` skips the filter subtree, so it tolerates the extra element)
  and live strfry. Verified against `wss://nostr-01.yakihonne.com`
  (strfry 0.9.6-8-g013d611): announce → negsync (rc=0) → resolve round-trips.
  Source of truth: `strfry/src/apps/relay/RelayIngester.cpp`
  `ingesterProcessNegentropy` (commit 013d611).
- `-Wl,--no-as-needed` is required on the Linux link line: the shared deps sit
  before `libipfs.a` and GNU ld's as-needed default would drop them.
- BoringSSL is merged INTO `libipfs.a` — no `-lssl`/`-lcrypto`.
- `stdout pollution` is real: node init prints through buffered C stdio and can
  surface after all .NET output at exit.

## Repos & remotes

- This repo: `git@github.com:rsafier/cipfs-dotnet.git` (branch `main`).
- C library: `https://github.com/rsafier/c-ipfs.git` (fork) /
  `https://github.com/RandyMcMillan/c-ipfs.git` (upstream). FFI work lands on a
  branch (e.g. `fix/dht-query-params`) and is pushed to the fork; PR #24
  tracks it.
