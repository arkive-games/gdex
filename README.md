# gdex

A headless Godot pack exporter and explorer. One binary serves multiple games through
named profiles, exposed as a CLI, a JSON-lines `serve` mode, and an `mcp` stdio server —
so tools and agents get programmatic access to a game's assets and data.

Built for the [arkive](https://github.com/arkive-games) game-wiki pipeline, as the Godot
counterpart to [uex](https://github.com/arkive-games/uex) (which does the same job for
Unreal Engine on CUE4Parse).

## What it does

- **Reads `.pck` containers** — format 2 and 3 (Godot 4.x), standalone or embedded in an
  executable, including the `PACK_REL_FILEBASE` offset convention and Godot 4.4's
  prefix-less paths.
- **Mirrors the `res://` tree to disk**, decoding textures on the way, in a layout a
  dataset pipeline can consume.
- **Decodes `.ctex`** (`CompressedTexture2D`): WebP and PNG payloads are passed through
  untouched; BC1/BC2/BC3/BC4/BC5/BC7 and the uncompressed formats (including half- and
  float-precision) are decoded and re-encoded.
- **Mines a game's managed assembly** for data the pack does not contain. This is
  per-game and currently implemented for one title; see [Slay the Spire 2](#slay-the-spire-2).

There is no CUE4Parse equivalent for Godot, so the container parser is this project's own
(`src/Gdex/Core/PckReader.cs`, ~110 lines). Only the codecs are borrowed —
[BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET) for block decompression and
[ImageSharp](https://github.com/SixLabors/ImageSharp) for WebP/PNG.

## Requirements

- .NET 10 SDK
- The game's `.pck` (or an executable with a pack embedded in it)

Encrypted packs are **not** supported — `gdex` reports them rather than guessing.

## Setup

```bash
cp profiles.example.json profiles.json
# edit profiles.json - fill in pck, outputDir, and optionally models per game
```

`profiles.json` is **gitignored** because it holds machine-specific paths.
`profiles.example.json` is the committed template.

Config resolution order, first match wins:

1. `--config <path>`
2. `GDEX_PROFILES` environment variable
3. `./profiles.json`
4. `profiles.json` beside the executable

### Profile fields

| field               | meaning                                                                 |
|---------------------|-------------------------------------------------------------------------|
| `pck`               | the `.pck`, or an executable with a pack embedded                       |
| `outputDir`         | root that `export` writes into                                          |
| `exportRoots`       | virtual-path prefixes to export; empty means the whole pack             |
| `excludeExtensions` | overrides the default exclusions (fonts, audio banks, streamed audio)   |
| `textureFormat`     | `webp` (default, lossless) or `png`, for textures that must be decoded  |
| `models`            | optional managed-assembly mining: `kind`, `assemblyDir`, `assembly`     |
| `versionFile`       | optional JSON copied into the export's `meta.json` for version stamping |

## Commands

Every command except `profiles`, `serve` and `mcp` takes `--profile <name>`.

```bash
# List configured games
gdex profiles

# Mount a pack and decode one sample per texture format present (the health gate)
gdex doctor --profile sts2

# Export to the profile's outputDir
gdex export --profile sts2
gdex export --profile sts2 --only images localization

# Browse the virtual filesystem
gdex list --profile sts2 images/atlases
gdex search --profile sts2 "*.tscn" --limit 50
gdex search --profile sts2 "card.*atlas" --regex

# Read one asset: text verbatim, binary formats described as JSON
gdex preview --profile sts2 localization/eng/cards.json

# Decode a texture to an image file
gdex preview-texture --profile sts2 images/ui/lock.png --out lock.png

# Mine the game's managed assembly for its dataset
gdex models --profile sts2
```

### Export layout

```
<outputDir>/
  res/          the res:// tree, mirrored
  index.json    every entry in the pack (path, size, encrypted)
  meta.json     pack format, Godot version, and the game's own version stamp
  models.json   the mined dataset, when the profile configures one
```

The tree mirrors virtual paths verbatim, with one deliberate exception. Godot rewrites
asset references to hashed files under `.godot/imported/`, which keeps the basename but
drops the source directory. `gdex` reads the `.import` descriptors to recover the mapping
and writes each decoded asset back at its **source** path, so
`.godot/imported/abrasive.png-fa7cc1a5….ctex` becomes
`res/images/packed/card_portraits/silent/abrasive.webp`.

**Textures keep their stored encoding where possible.** Most of a Godot pack's textures are
WebP or PNG streams with a `GST2` header on front; those are written through byte-for-byte.
Decoding them only to re-encode would spend CPU to lose quality, and for a WebP-consuming
pipeline would mean two lossy generations to arrive back where it started. Only
block-compressed and raw payloads are decoded, and those default to lossless WebP.

### serve — JSON-lines over stdin/stdout

Serves **all** profiles from one process, mounting each lazily on first use. One
request/response per line:

```
> {"id":1,"cmd":"list","profile":"sts2","args":{"path":"images"}}
< {"id":1,"ok":true,"result":[ ... ]}
```

Commands: `profiles`, `info`, `list`, `search`, `preview`, `preview-texture`, `export`,
`models`, `shutdown`. Failures come back as `{"id":..,"ok":false,"error":"..."}` rather
than ending the session.

### mcp — MCP stdio server

Tools: `profiles`, `pack_info`, `list_dir`, `search_paths`, `preview_asset`,
`preview_texture`, `export_assets`, `mine_models`. Every tool except `profiles` takes a
`profile` argument, so one server covers every configured game.

```bash
dotnet publish src/Gdex -c Release -o publish
claude mcp add gdex --scope user \
  -e GDEX_PROFILES=/path/to/gdex/profiles.json \
  -- /path/to/gdex/publish/gdex.exe mcp
```

## Multiple games

Profiles *are* games. A `profile` argument threads through every operation and mounts are
cached per profile, so one `serve` or `mcp` process transparently serves every configured
game. Adding a game means adding a profile entry — no code changes, unless it needs
assembly mining.

## Slay the Spire 2

STS2 is a C# Godot game, and its pack contains **no card database**: every `.cs` file
inside it is a 1-byte placeholder, and the real definitions are C# classes — one per card,
relic, monster, encounter and so on — compiled into `sts2.dll`. The pack supplies the
localized text and the art; the assembly supplies the numbers. `ModelId` joins them:

```
localization/eng/cards.json   "ABRASIVE.description": "Gain {DexterityPower:diff()} Dexterity…"
models.json Cards/Abrasive    Id {CARD, ABRASIVE}, cost 3, DynamicVars.DexterityPower._baseValue 1
```

`gdex models --profile sts2` reflects that assembly, producing ~1,650 models across Cards
(584), Relics (297), Powers (307), Monsters (124), Encounters, Events, Potions, and the
card/relic/potion pools.

Two hazards make this harder than ordinary reflection, and both **crash the process rather
than throwing**, so no `catch` can intercept them: `Godot.NativeInterop` P/Invokes into
symbols exported by the Godot executable, and in any other host those pointers are unbound.

1. **Property getters are arbitrary code.** Some `string`-typed properties call Godot's
   `StringExtensions.Capitalize`, so filtering on the declared type cannot make invocation
   safe. Fields are therefore read instead — reading one executes nothing. Only a small
   curated set of pure data carriers (`DynamicVarSet`, `LocString`, `CardEnergyCost`,
   `ModelId`) have their getters invoked, because the constructor leaves those fields null
   and they hold the dataset's numbers.
2. **Static initializers are arbitrary code too**, and reflection runs them before it will
   read a field. Thirteen model types in the current build build a `Godot.StringName` in
   their `.cctor`.

Since the hostile members cannot be identified without running them, they are discovered
by crashing. Mining runs in a child process that records what it is about to attempt; when
it dies, that file names the culprit, which is added to a skip list and the child re-runs.
This converges in as many attempts as there are hostile members (15 on the current build,
about 90 seconds) and self-heals when a game patch introduces new ones.

Everything lost this way is reported under `limitations` in `models.json`, so a consumer
can distinguish a value that is absent from one that was never readable. The known gaps
are 12 individual models, one hostile getter, and the fields declared on `RelicModel`
(readable per-relic fields are unaffected). Closing them entirely would mean hosting the
miner inside the game's own runtime, which is a different project.

All STS2-specific logic lives in one file, `src/Gdex/Games/Sts2Models.cs`, mirroring how
`uex` quarantines its per-game decoding.

## Development

```bash
dotnet build
dotnet test                                            # 75 tests, no game files needed
dotnet run --project src/Gdex -- doctor --profile sts2  # real-pack smoke test
dotnet publish src/Gdex -c Release -o publish
```

Unit tests cover the pure logic — the pack reader (against synthetic packs built in-test),
path planning, virtual-filesystem queries, the import map, and the texture/image header
parsers. None of them need a game installed. Real-game verification is `doctor`, which
mounts a pack and fully decodes one asset per texture format actually present in it, so
every decode path the pack exercises gets covered rather than whichever happens to sort
first.

## License

Copyright (c) 2026 Yihao Liu (tc-imba)

Licensed under the [Apache License 2.0](LICENSE).

`gdex` depends on [BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET) (MIT/public
domain) and [ImageSharp](https://github.com/SixLabors/ImageSharp), pinned to 2.1.x because
that is the last Apache-2.0 line — 3.x moves to the Six Labors Split License.
