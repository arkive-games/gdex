# gdex — Godot pack export & exploration

Standalone .NET 10 console tool. The Godot counterpart to `uex` (E:\arkive-games\uex, same
shape, CUE4Parse/UE), feeding the arkive pipeline (E:\arkive-games\arkive) and giving agents
pack access via CLI, `serve` (JSON-lines), and `mcp` (stdio MCP server).

## Commands
- Build: `dotnet build` — Test: `dotnet test` (75 tests, no game files needed)
- Run: `dotnet run --project src/Gdex -- <cmd>`
- Publish: `dotnet publish src/Gdex -c Release -o publish`
- Real-pack health check: `dotnet run --project src/Gdex -- doctor --profile sts2`
  (STS2 is installed locally at D:\SteamLibrary\steamapps\common\Slay the Spire 2)

## Architecture
- `Config/ProfilesConfig` — named per-game profiles (profiles.json, gitignored: machine paths).
  Resolution: --config > GDEX_PROFILES env > ./profiles.json > exe dir.
- `Core/PckReader` — **this project's own** GDPC parser; there is no CUE4Parse-for-Godot.
  Pure, stream-based, so tests drive it with synthetic packs. Handles format 2/3, embedded
  packs (trailing footer), and `PACK_REL_FILEBASE`.
- `Core/PckFile` — an open pack; serialises reads on one FileStream, safe to share.
- `Core/PackManager` — lazily mounts one pack per profile, cached; every operation takes a
  `profile` → one process serves many games. Failed mounts are not cached (retryable).
- `Core/OutputPaths`, `Core/VfsQuery`, `Core/ImportMap` — pure, unit-tested (no game needed).
- `Core/ExportRunner` — batch export, parallel (BC7 on big atlases dominates wall clock).
- `Formats/CompressedTexture` — `.ctex` GST2 → image. `Formats/GodotImage` — `.image` GDIM.
- `Games/Sts2Models.cs` — ALL STS2-specific logic isolated here, exactly as `uex` isolates
  AION2 in `Core/Aion2Dat.cs`. `Games/ModelMiner` — the crash-and-learn child-process driver.
- `Serve/` — JSON-lines stdin/stdout server. `Mcp/` — MCP stdio server, same ops.

## Format facts (verified against the real STS2 pack, 2026-07-30)
- **pck header**: magic, format version, engine major/minor/patch, pack flags, file base
  (u64), then for v3 a directory offset (u64), then 16 reserved words. Matches upstream
  `core/io/pck_packer.cpp`.
- **`PACK_REL_FILEBASE` (flag 2) is set unconditionally by modern Godot** — entry offsets are
  relative to the file base. Ignoring it shifts every payload by that base and still reads
  plausible bytes rather than failing. This cost real debugging time and is now a mutation-
  verified regression test (`ResolvesOffsetsRelativeToFileBase`).
- **Godot 4.4+ stores paths without the `res://` prefix.** `NormalisePath` accepts both.
- **`.ctex` GST2**: header is 52 bytes; PNG/WebP payloads are preceded by a `u32` length,
  raw payloads are **not**. Offset 8/12 hold the *true* size; offset 40/42 hold the
  *block-aligned* size (3440x1613 stored as 3440x1616), so decoded images must be cropped.
- **`.dpitex` is not a texture** — it is `RSCC`, a zstd-compressed binary resource. Copied raw.
- **`.cs` files in a C# game's pack are 1-byte placeholders.** The code is in the assembly.

## Conventions
- Unit tests must not require game files; real-pack verification is `doctor`.
- **Texture passthrough is deliberate.** WebP/PNG payloads Godot merely wrapped are written
  byte-for-byte; only block-compressed/raw payloads are decoded, defaulting to lossless
  WebP. arkive's `resource-*` repos are WebP, so decoding to PNG would force the pipeline
  into a lossy round trip back to WebP.
- ImageSharp is pinned to **2.1.x**: the last Apache-2.0 line (3.x switches to the Six
  Labors Split License), keeping this repo cleanly Apache-2.0.
- Test files get `using Xunit;` via `<Using Include="Xunit" />` in the csproj.
- English only in repo content (arkive convention), including comments and commit messages.

## The uncatchable-crash problem (read before touching Games/)
`Godot.NativeInterop` P/Invokes into symbols exported by the *Godot executable*. In any other
host those function pointers are unbound, so touching them raises an access violation
(0xC0000005) that terminates the process — **no exception, no unwind, no `catch`**. Two
consequences that are load-bearing, not defensive:
1. **Mining always runs in a child process.** In-process would kill a `serve`/`mcp` session.
2. **Hostile members are found by crashing.** The child writes what it is about to attempt to
   a progress file *before* attempting it; on death, the parent reads that file, adds the
   token to a skip list, and re-runs. Tokens are `cctor:<Type>` and `prop:<Type>.<Prop>`.
   Converges in ~15 attempts / ~90s on the current build and self-heals across game patches.

Read fields, not properties: a getter is arbitrary code, and filtering on the declared type
does not help (a `string` property can call into Godot). Only the curated carriers in
`MaterialisableTypeNames` get their getters invoked, because the constructor leaves those
fields null and they hold the actual numbers (`DynamicVars` is every card's damage/block).

Losses are always reported under `limitations` in models.json — a consumer must be able to
tell "absent" from "never readable". Never silently emit a guessed value.

## Plan / history
Design spec: docs/superpowers/specs/2026-07-30-gdex-godot-extractor-design.md
