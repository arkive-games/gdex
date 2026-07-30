# gdex — Godot pack extractor: design

Date: 2026-07-30
Status: implemented

## Goal

A headless Godot pack exporter and explorer, feeding the arkive game-wiki pipeline the way
`uex` does for Unreal Engine. First target: **Slay the Spire 2** (Godot 4.5.1, C#), which is
to become an arkive wiki game alongside aion2 and palworld.

## Why not an existing tool

There is no CUE4Parse equivalent for Godot. That is the structural asymmetry with `uex`:
`uex` stands on a mature parsing library, `gdex` has no such foundation.

| Candidate | Verdict |
|---|---|
| `Pixel.Godot.Pck` (the only real NuGet) | Writer-oriented API (`PckMode.Create`, `AddFile`); no read-side random access. Rejected. |
| `Not-Parker/godot-pck-reader` | Source drop, metadata only, no extraction. Rejected. |
| `GodotPCKExplorer` | Strongest: C#, Godot 3+4, embedded and encrypted packs, UI-independent. But an app, not a package, and no `.ctex` decoding. Rejected as a dependency; useful as a cross-check oracle. |
| `Bioruebe/godotdec` | C# unpacker, `.png`/`.ogg` only, not a library. Rejected. |
| GDRE Tools (`gdsdecomp`) | The dominant Godot RE tool, but a Godot engine module — not referenceable from .NET, and coarse-grained (whole-project recovery, no random access). Rejected as a dependency; useful as an oracle. |

**Decision: own the container, rent the codecs.** The GDPC container is a ~110-line
table-of-contents parse, and owning it buys read-side random access and the ability to fix
format issues directly. Only the genuinely hard, well-solved parts are borrowed:
BCnEncoder.Net for BC block decompression, ImageSharp for WebP/PNG.

The hand-written header layout was later corroborated exactly by upstream's
`core/io/pck_packer.cpp`.

## What STS2 actually contains

Established by reading the real 1.9 GB pack before designing anything:

| | Finding |
|---|---|
| Container | `GDPC` format 3, Godot 4.5.1, `flags=2` (`PACK_REL_FILEBASE`), **0 of 15,658 files encrypted** |
| Scenes/resources | `.tscn`/`.tres` are **plain text** — no binary resource decoder needed. The single biggest simplification over UE. |
| Textures | 3,485 `.ctex` / 1.2 GB. Two thirds are WebP payloads; the rest are BC3 or BC7. Variant sets are **disjoint** — no image ships both plain and compressed, so BC7 is unavoidable (the card-art atlases are BPTC-only). |
| Localization | 46 plain JSON files (`cards.json` 94 KB, `relics.json` 88 KB, `events.json` 111 KB, …) |
| Scripts | **`.cs` files are 1-byte placeholders.** 3,331 files, 3,331 bytes total. |
| Data | **No card database in the pack at all.** `icudt_godot.dat` is ICU data, not game data. |

The game logic lives in `data_sts2_windows_x86_64/sts2.dll` — a 9.3 MB managed .NET 9
assembly, unobfuscated, shipped with 5.3 MB of XML doc comments. The pack's placeholder
paths reveal the full class inventory for free: `src/Core/Models/Cards/Abrasive.cs` and 1,686
siblings across Cards (585), Relics (298), Powers (276), Monsters (127), Encounters (96),
Events (69), Potions (65), and the pools.

So a pure pack extractor would recover every string and every image, and **none of the
numbers**. The localization confirms the split — `"Gain {DexterityPower:diff()} Dexterity"`
carries the template; the magnitude is in C#.

## Architecture

Two subsystems, deliberately separate:

- **`gdex` proper** — engine-generic. Knows Godot, knows nothing about STS2. The reusable asset.
- **The model miner** — loads `sts2.dll` and reflects. Inherently per-game, quarantined in
  `Games/Sts2Models.cs`, exactly as `uex` quarantines AION2 in `Core/Aion2Dat.cs`.

Shell copied wholesale from `uex` because it is proven: `profiles.json` for multi-game, one
lazily-mounted pack per profile, every operation taking a `profile`, three frontends (CLI /
`serve` / `mcp`), pure unit-tested core plus a real-asset `doctor` health gate.

## Export contract

```
<outputDir>/
  res/          the res:// tree, mirrored verbatim
  index.json    every pack entry (path, size, encrypted)
  meta.json     pack format, Godot version, game version stamp
  models.json   the mined dataset + explicit limitations
```

Decisions embedded here:

- **Mirror `res://` exactly.** A Python stage finds any asset by its in-game path.
- **One deliberate exception**: Godot rewrites references to hashed files under
  `.godot/imported/`, which keeps the basename but drops the source directory. The
  `.import` descriptors recover the mapping — the descriptor's own path *is* the source path
  (the editor-only `[deps]` section is stripped on export), and its `path=`/`path.<variant>=`
  keys name the derived artifacts. Decoded assets are written back at their source paths.
- **Textures keep their stored encoding.** WebP/PNG payloads Godot merely wrapped are passed
  through byte-for-byte; only block-compressed and raw payloads are decoded, defaulting to
  lossless WebP. arkive's `resource-*` repos are WebP, so decoding to PNG would force a
  WebP→PNG→WebP round trip: two lossy generations and wasted CPU to arrive back where it
  started. Configurable per profile (`textureFormat`).
- **Text stays text.** No serialization step at all.
- **Version stamping matters more than it would for a finished game.** STS2 is in early
  access and repacks constantly; a dataset built from a stale export must be detectable.

## The uncatchable-crash problem

The dominant engineering constraint, discovered by spiking before committing to the design.

`Godot.NativeInterop` P/Invokes into symbols exported by the *Godot executable*. In any other
host those pointers are unbound, so touching them raises an access violation that terminates
the process — no exception, no unwind, nothing to `catch`. Three findings, in the order they
were learned:

1. **The model hierarchy is engine-free.** `Abrasive : CardModel : AbstractModel : object`,
   parameterless constructor, and `Activator.CreateInstance` works — 100% instantiation
   across every model group. The `Models/` ⊥ `Nodes/` split holds.
2. **But property getters are arbitrary code.** `ActModel.DefeatedAllEnemiesAchievement`
   returns a `string` — a safe *type* — and its getter calls Godot's
   `StringExtensions.Capitalize`. Type-based filtering is therefore structurally
   insufficient. **Resolution: read fields, not properties.** Reading a field executes
   nothing, and auto-properties still come through via their backing fields.
3. **Static initializers are also arbitrary code**, and reflection runs them before it will
   read a field. Thirteen model types build a `Godot.StringName` in their `.cctor`. And
   fields-only turned out to be *safe but incomplete*: `_dynamicVars`, `_energyCost`,
   `_keywords` and `_tags` are null on a fresh instance, materialised lazily by their
   getters — and `_dynamicVars` holds every damage and block value in the game.

Final strategy: **fields by default, plus a curated getter allowlist** for four pure data
carriers (`DynamicVarSet`, `LocString`, `CardEnergyCost`, `ModelId`), made safe to be wrong
about by a crash-and-learn loop.

### Crash-and-learn

Hostile members cannot be identified without running them, so they are discovered by
crashing. Mining runs in a child process which writes the operation it is about to attempt to
a progress file *before* attempting it. On death, the parent reads that file — the only
evidence an access violation leaves — adds the token (`cctor:<Type>` or
`prop:<Type>.<Prop>`) to a skip list, and re-runs.

This converges in as many attempts as there are hostile members (15 on the current build,
~90 seconds), needs no prediction, and self-heals when a game patch introduces new ones.

Everything lost is reported under `limitations` in `models.json`, so a consumer can
distinguish absent from never-readable. Current gaps: 12 individual models, one getter, and
the fields declared on `RelicModel` (per-relic fields unaffected). Closing them would mean
hosting the miner inside the game's own runtime — a different project.

## Verification

Unit tests never need the game: the pack reader runs against **synthetic packs built
in-test**, covering format 2 and 3, relative and absolute file bases, embedded packs,
per-file encryption flags, and both path spellings. Path planning, VFS queries, the import
map and the texture/image header parsers are pure and covered directly. 75 tests, ~120 ms.

The `PACK_REL_FILEBASE` test is **mutation-verified**: reintroducing the original bug
(ignoring the flag) fails 2 tests. That bug shifted every payload by 112 bytes and still read
plausible-looking data rather than failing, so only a content assertion catches it.

Real-asset verification is `doctor`, which decodes one sample per storage/pixel-format pair
*actually present* in the pack rather than whichever sorts first — this is what surfaced
`RGBAH`, a format the first implementation had dismissed as unused. Decoded output was also
checked visually (card art, power icons with alpha), because "decodes without throwing" is
not the same as "looks right".

Full STS2 run: 8,480 text + 3,485 textures + 7 images + 3,551 raw, 135 skipped, **0 failed**.

## Scope excluded from v1

- `.gdc` GDScript decompilation (51 editor-addon files, no data value)
- FMOD bank extraction (316 MB, a separate problem)
- Binary `.res`/`.scn`/`.dpitex` (`RSCC`, zstd-compressed resources — one file each)
- Encrypted packs (no target needs them; reported rather than guessed at)
- Godot 3 pack format 1
- Writing or repacking — read-only, like `uex`

## Follow-ups

- Cross-check a sample of decoded textures against GDRE Tools / GodotPCKExplorer output.
- Static IL analysis as a fallback for the 13 hostile types, recovering base-class field
  values without executing them.
- `tools/apps/sts2` pipeline in arkive: join `models.json` against `localization/eng/*.json`,
  slice the card atlases via their `.tpsheet` regions, emit `data-sts2`/`resource-sts2`.
