<div align="center">
  <img src="docs/assets/endfield-icon.png" alt="EndfieldStudio Logo" width="144" height="144" />
  <h1>EndfieldStudio</h1>
  <p>Unity asset extraction tool with VFS decryption, UnityFS deobfuscation, and media decoding</p>
  <p>
    <img src="https://img.shields.io/badge/.NET_9-18181B?style=flat-square&logo=dotnet&logoColor=512BD4" alt=".NET 9" />
    <img src="https://img.shields.io/badge/C%23-18181B?style=flat-square" alt="C#" />
    <img src="https://img.shields.io/badge/UnityFS-18181B?style=flat-square&logo=unity&logoColor=white" alt="UnityFS" />
    <img src="https://img.shields.io/badge/Linux_%7C_Windows_x64-18181B?style=flat-square" alt="Linux | Windows x64" />
  </p>
  <p>
    <strong>English</strong> | <a href="README.zh-CN.md">简体中文</a>
  </p>
  <p>
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="docs/assets/epigraph-en-dark.svg" />
      <source media="(prefers-color-scheme: light)" srcset="docs/assets/epigraph-en-light.svg" />
      <img src="docs/assets/epigraph-en-light.svg" alt="You can clearly identify different lines and symbols. Every piece of data converges in your gaze. — Endfield Industries" width="560" />
    </picture>
    <br />
    <sub>“You can clearly identify different lines and symbols. Every piece of data converges in your gaze.” — Endfield Industries</sub>
  </p>
</div>

---

Built on [Escartem/AnimeStudio](https://github.com/Escartem/AnimeStudio), with outer VFS decryption ported from [fluffy-dumper](https://github.com/Escartem/fluffy-dumper) and a CLI extraction pipeline (`endfield-dump`).

## Origin

| Module                                       | Source                                                                             | Role                                                                                          |
| -------------------------------------------- | ---------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------- |
| AnimeStudio core                             | [Escartem/AnimeStudio](https://github.com/Escartem/AnimeStudio)                    | Unity asset parsing, VFSAES deobfuscation, Texture2D decoding                                 |
| `AnimeStudio.Endfield`                       | Ported from [fluffy-dumper](https://github.com/Escartem/fluffy-dumper) (Rust → C#) | Outer VFS decryption: ChaCha20, CRC32, `.blc`/`.chk`, SparkBuffer, AKPK, USM                  |
| `AnimeStudio.Endfield.Cli` (`endfield-dump`) | Original                                                                           | CLI orchestrating Stage 1 + 2 + 3 and the `model` / `vfx` / `scene` / `audio` / `video` tools |

## Features

* **VFS & Asset Pipeline (`extract`, `original`)**: ChaCha20 outer VFS decryption (`.blc`/`.chk`, codeVersion 4 & 5) → UnityFS (VFSAES + LZ4Inv) → `Texture2D` (PNG/BMP/TGA), `Mesh` (OBJ), `TextAsset` (bytes), and `Material`/`Mesh`/`Shader` JSON sidecars. Supports 51-category sorting (`--classify`), PBR texture filtering (`--exclude-material`), regex matching, and `_index.jsonl` output.
* **3D Models, VFX & Scenes (`model`, `vfx`, `scene`)**: Rigged character FBX + ACL bone/morph animations ([Character Export](docs/character-export.md)), VFX prefabs/curves/meshes ([VFX Export](docs/vfx-export.md)), and streamed PC static LOD0 FBX scenes ([Scene Export](docs/scene-export.md)).
* **Tables & Lua (`dump`)**: SparkBuffer binary tables → JSON (byte-identical to `fluffy-dumper`) and XXTEA + base64 Lua decryption.
* **Audio (`audio`)**: Wwise AKPK `.pck` → WEM / WAV (`vgmstream-cli`) / MP3 (`vgmstream` stdout → `ffmpeg libmp3lame` pipe, without intermediate WAV files on disk), `AudioDialog` path mapping, language selection, hotfix layering, and `PLUG` preservation.
* **Video (`video`)**: Native C# CRI USM demuxer (MPEG-2 + HCA/ADX/AIX) → MP4 via `ffmpeg -c copy` (no re-encoding).
* **Throughput & Memory**: Bounded `Channel` backpressure (serial Stage 1 → N-thread Stage 2+3), chunk batching, memory budget cap, LOH compaction GC (250k+ bundles without OOM), atomic filename claiming, and bounds-checked binary parsing. Benchmarks: [docs/performance.md](docs/performance.md).

## Architecture

```mermaid
flowchart LR
    VFS[("StreamingAssets / VFS")] --> S1["Stage 1: Outer VFS<br/>(AnimeStudio.Endfield · ChaCha20)"]
    S1 -->|"Channel (backpressure)"| S2["Stage 2: Inner UnityFS<br/>(AnimeStudio · VFSAES + LZ4Inv)"]
    S2 --> S3["Stage 3: Asset Decode<br/>(PNG / OBJ / FBX / VFX / Scene)"]
    S1 --> Data["SparkBuffer / XXTEA<br/>(Table JSON · Lua)"]
    S1 --> Audio["AKPK + AudioDialog<br/>(vgmstream-cli → ffmpeg → MP3)"]
    S1 --> Video["C# USM Demuxer<br/>(ffmpeg -c copy → MP4)"]
```

## Repository Structure

```text
EndfieldStudio/
├── AnimeStudio.Endfield/              # Outer VFS decryption, SparkBuffer, Lua, AKPK, USM
│   ├── Keys.cs                        # ChaCha20 / XXTEA / UnityHashSecret keys
│   ├── BlockType.cs                   # 25 BlockType enum
│   ├── BlockHashes.cs                 # 25 VFS directory hashes
│   ├── ChaCha20.cs                    # ChaCha20 stream cipher
│   ├── VfsParser.cs                   # .blc metadata + CRC32
│   ├── VfsLoader.cs                   # .chk streaming reader
│   ├── Xxtea.cs                       # XXTEA decryption
│   └── Processors/
│       ├── LuaProcessor.cs            # Lua base64 + XXTEA
│       ├── SparkBuffer.cs             # Binary Table → JSON
│       ├── AkpkCrypto.cs              # AKPK ChaCha20 deobfuscation
│       ├── AkpkPackage.cs             # Wwise PCK parser
│       ├── AudioMap.cs                # AudioDialog.bytes → WEM path map
│       └── UsmDemuxer.cs              # CRI USM demuxer
├── AnimeStudio.Endfield.Cli/          # CLI tool (endfield-dump)
│   ├── Program.cs                     # list / dump / inspect / extract / audio / video / model / vfx / scene
│   ├── Program.Audio.cs               # Audio filtering & media output
│   ├── Program.Original.cs            # Original-path export & decoding
│   ├── Program.Original.Resources.cs  # Embedded streams & media range redaction
│   └── OriginalAssetManifest.cs       # BundleManifest path mapping
├── AnimeStudio.Endfield.Tests/        # Regression test runner
├── AnimeStudio/                       # Upstream AnimeStudio + Kyaru.Texture2DDecoder
├── AnimeStudio.GUI/                   # Upstream WPF GUI
├── AnimeStudio.CLI/                   # Upstream CLI
└── docs/                              # Benchmarks, validation, and export guides
```

## Quick Start

### Prerequisites

* **.NET 9 SDK** (Linux x64 or Windows x64; `Kyaru.Texture2DDecoder` selects the platform native library automatically)
* **`vgmstream-cli`** (only for WAV/MP3 audio; see [Installing `vgmstream-cli`](#installing-vgmstream-cli))
* **`ffmpeg`** (only for MP3 audio / MP4 video; auto-detected from `PATH`)

### Build

```bash
# Linux
cd EndfieldStudio
dotnet build AnimeStudio.Endfield.Cli/AnimeStudio.Endfield.Cli.csproj -c Release
# Output: AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll
```

```powershell
# Windows
cd EndfieldStudio
dotnet build AnimeStudio.Endfield.Cli\AnimeStudio.Endfield.Cli.csproj -c Release
# Output: AnimeStudio.Endfield.Cli\bin\Release\net9.0\endfield-dump.dll
```

`endfield-dump` targets .NET 9. The upstream GUI and CLI retain `net8.0-windows` and `net9.0-windows` targets for `build.ps1`.

### Global Command (Optional)

**Linux:**

```bash
./install.sh
```

Or create `~/.local/bin/endfield-dump` manually:

```bash
cat > ~/.local/bin/endfield-dump << 'EOF'
#!/usr/bin/env bash
exec dotnet "/path/to/EndfieldStudio/AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll" "$@"
EOF
chmod +x ~/.local/bin/endfield-dump
```

**Windows (Admin PowerShell):**

```powershell
@'
@echo off
dotnet "C:\path\to\EndfieldStudio\AnimeStudio.Endfield.Cli\bin\Release\net9.0\endfield-dump.dll" %*
'@ | Set-Content "$env:ProgramFiles\endfield-dump\endfield-dump.cmd"
```

Alternatively, add the build output directory to `PATH` and invoke `dotnet endfield-dump.dll`:

```powershell
$env:PATH += ";C:\path\to\EndfieldStudio\AnimeStudio.Endfield.Cli\bin\Release\net9.0"
dotnet endfield-dump.dll extract --vfs .\StreamingAssets --out .\out --exclude-material --classify --threads 16
```

### Installing `vgmstream-cli`

WAV/MP3 decoding requires `vgmstream-cli`:

1. **From `fluffy-dumper` (recommended)**:

   ```bash
   git clone https://github.com/Escartem/fluffy-dumper.git
   # Build per fluffy-dumper's README:
   # Linux:   fluffy-dumper/vgmstream/bin/linux/vgmstream-cli
   # Windows: fluffy-dumper\vgmstream\bin\windows\vgmstream-cli.exe
   ```

   Place `fluffy-dumper/` alongside `EndfieldStudio/` for automatic detection, or specify `--vgmstream <path>`:

   ```bash
   endfield-dump audio --vfs ./StreamingAssets --out ./audio \
       --vgmstream ./fluffy-dumper/vgmstream/bin/linux/vgmstream-cli \
       --language chinese --format mp3 --threads 16
   ```

2. **System package**: `sudo apt install vgmstream` (Ubuntu/Debian, may be an older version), `winget install vgmstream` (Windows), or build from [vgmstream.org](https://vgmstream.org/) and add to `PATH`. Once on `PATH`, `--vgmstream` is unnecessary.

3. **Skip decoding**: Use `--format wem` to export raw `.wem` files without `vgmstream-cli`.

## Usage & CLI Reference

> On Windows without a global wrapper, replace `endfield-dump` with `dotnet endfield-dump.dll`.
> `--vfs` expects the directory containing `VFS/` (typically `<game>/Endfield_Data/StreamingAssets`), not the game installation root.

| Asset Type / Task                                                             | Command    | Summary                                                                                          |
| ----------------------------------------------------------------------------- | ---------- | ------------------------------------------------------------------------------------------------ |
| [Images & Textures](#1-images--textures-extract)                              | `extract`  | Stage 1 + 2 + 3 full pipeline, regex-export images (PNG / BMP / TGA)                             |
| [3D Models, Animations, VFX & Scenes](#2-3d-models-animations-vfx--scenes-model--vfx--scene) | `model`    | [Export rigged character FBX](docs/character-export.md), ACL animations, PNGs, and material maps |
| [3D Models, Animations, VFX & Scenes](#2-3d-models-animations-vfx--scenes-model--vfx--scene) | `vfx`      | [Archive VFX prefabs](docs/vfx-export.md), curves, material slots, PNGs, and OBJ meshes          |
| [3D Models, Animations, VFX & Scenes](#2-3d-models-animations-vfx--scenes-model--vfx--scene) | `scene`    | [Export streamed PC scenes](docs/scene-export.md) (static LOD0 FBX + material/PNG sidecars)      |
| [Audio](#3-audio-audio)                                                       | `audio`    | Extract Wwise audio (WEM / WAV / MP3) with `AudioDialog` mapping                                 |
| [Video](#4-video-video)                                                       | `video`    | Extract videos (USM / MP4) via native demuxer + `ffmpeg`                                         |
| [Tables & Lua Scripts](#5-tables--lua-scripts-dump)                           | `dump`     | Stage 1 decrypt to disk (Lua auto-decrypted, Table→JSON, USM/others raw)                         |
| [Original-Path Non-Media Assets](#6-original-path-non-media-assets-original)  | `original` | Export non-media assets under source paths with `_index.jsonl`                                   |
| [VFS Index & Bundle Inspection](#7-vfs-index--bundle-inspection-list--inspect) | `list`     | List BlockTypes with chunk/file counts (`--list-files` / `--json`)                               |
| [VFS Index & Bundle Inspection](#7-vfs-index--bundle-inspection-list--inspect) | `inspect`  | Inspect bundle internal object distribution and export matching manifest                         |

---

### 1. Images & Textures (`extract`)

```bash
# Categorize into 51 subdirs and skip T_* PBR material textures
endfield-dump extract \
    --vfs ./StreamingAssets --out ./out \
    --exclude-material --classify --threads 16 \
    --format png --png-compression fast --max-memory-gb 64

# Match specific asset names by regex
endfield-dump extract \
    --vfs ./StreamingAssets --out ./out \
    --asset-name '^pic_\d+_chr_\d+_[a-z]+$' --threads 16 --format png
```

| Option                  | Default                | Description                            |
| ----------------------- | ---------------------- | -------------------------------------- |
| `--vfs <path>`          | required               | StreamingAssets directory              |
| `--out <dir>`           | required               | Output directory                       |
| `--asset-name <regex>`  | none                   | Filter by asset name regex             |
| `--bundle-name <regex>` | none                   | Filter by bundle filename regex        |
| `--types <T>`           | Texture2D              | Object types to export (repeatable)    |
| `--block <type>`        | Bundle                 | BlockType to process (repeatable)      |
| `--threads N`           | min(CPU, 16)           | Parallel thread count                  |
| `--limit N`             | 0 (all)                | Process only the largest N bundles     |
| `--min-size N`          | 0                      | Skip files smaller than N bytes        |
| `--format <f>`          | png                    | Output format: png / bmp / tga         |
| `--png-compression <c>` | fast                   | PNG compression: none / fast / default |
| `--max-memory-gb N`     | 64                     | Memory budget cap (GB)                 |
| `--exclude-material`    | false                  | Skip `T_` prefix PBR slot textures     |
| `--classify`            | false                  | Auto-categorize images into 51 subdirs |
| `--scratch <dir>`       | /dev/shm/efend-bundles | Intermediate scratch directory         |
| `--keep-bundles`        | false                  | Keep intermediate bundle files (debug) |
| `--no-chunk-batching`   | false                  | Disable per-chunk batching (debug)     |

---

### 2. 3D Models, Animations, VFX & Scenes (`model` / `vfx` / `scene`)

```bash
# Rigged character FBX + decoded ACL animations + PNG textures (Windows x64)
endfield-dump model --vfs ./StreamingAssets --out ./models --asset-path '<regex>'

# VFX prefabs, particle settings, curves, material slots, PNGs, and OBJ meshes
endfield-dump vfx --vfs ./StreamingAssets --out ./vfx --asset-path '<regex>'

# Streamed PC static LOD0 scene FBX (Windows x64)
endfield-dump scene --vfs ./StreamingAssets --out ./scenes --scene-id <pc_streaming_id>
```

Available CLI flags:

```text
endfield-dump model --vfs <streaming_assets_path> --out <dir> --asset-path <regex>
                    [--root-name <regex>] [--model-path <regex>] [--list] [--threads N]
                    [--base-vfs <fallback_streaming_assets>] [--split-animations]
                    [--no-animations] [--animation-name <regex>]
                    [--animation-rules <root_clip_rules.json>]
                    [--max-memory-gb N] [--scratch <dir>] [--keep-bundles]

endfield-dump vfx   --vfs <streaming_assets_path> --out <dir> --asset-path <regex>
                    [--base-vfs <fallback_streaming_assets>] [--list] [--threads N]
                    [--max-memory-gb N] [--scratch <dir>] [--keep-bundles]

endfield-dump scene --vfs <streaming_assets_path> --out <dir> --scene-id <pc_streaming_id>
                    [--base-vfs <fallback_streaming_assets>] [--list]
```

Guides: [Character Export](docs/character-export.md) · [VFX Export](docs/vfx-export.md) · [Scene Export](docs/scene-export.md) · [Shader Export Plan](docs/shader-export-plan.md).

---

### 3. Audio (`audio`)

```bash
# Raw WEM (fastest, ~6s for Chinese voice, 1.2 GB)
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language chinese --format wem --block voice --threads 16

# WAV (PCM 16-bit, ~23s, 12 GB)
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language chinese --format wav --block voice --threads 16

# VBR MP3 (~3m, ~2.7 GB)
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language chinese --format mp3 --mp3-quality high --block voice --threads 16

# All languages and audio blocks (music + sfx + voice + audit)
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language all --format mp3 --block all --threads 16

# Skip unmapped WEMs and PLUG containers
endfield-dump audio --vfs ./StreamingAssets --out ./named-audio \
    --language chinese --format wem --skip-unmapped

# Filter operator paths before reading/decoding WEM payloads
endfield-dump audio --vfs ./StreamingAssets --out ./operator-audio \
    --language chinese --block voice --operator-only --format wem

# Hot-update layer with base installation as AudioDialog fallback
endfield-dump audio --vfs ./Endfield_HotUpdate/Endfield_Data/StreamingAssets \
    --base-vfs ./Endfield/Endfield_Data/StreamingAssets --out ./hotfix-audio \
    --language chinese --block hotfixaudio --skip-unmapped
```

Paths are resolved from `AudioDialog.bytes` (e.g., `voice/chinese/v1d1/characters/chr_0027_tangtang/chr_xxx_combat.mp3`; see [docs/audio-v144-mapping-issue.md](docs/audio-v144-mapping-issue.md)). Unmapped WEMs are written to `unmapped/<id>.{wem,wav,mp3}`. `--audio-filter <regex>` is case-insensitive and skips unmapped entries; `--operator-only` matches `Characters/chr_\d+`. Valid `PLUG` containers are preserved byte-for-byte under `plugins/<Block>/<PCK basename>/<id>.plug` during unfiltered exports, and excluded when `--skip-unmapped` or path filters are set.

`nonvoice` selects `Audio`, `InitialAudio`, `AuditAudio`, and `HotfixAudio` (`HotfixAudio` may still contain voice). `hotfixaudio` selects the requested language blocks plus `HotfixAudio`. A sibling `<game>_HotUpdate` directory is auto-detected when starting from the base game without `--base-vfs`. An explicit `--base-vfs` only supplies `AudioDialog` when absent from the primary layer; it does not merge audio packages.

| Option                   | Default  | Description                                                              |
| ------------------------ | -------- | ------------------------------------------------------------------------ |
| `--vfs <path>`           | required | StreamingAssets directory                                                |
| `--out <dir>`            | required | Output directory                                                         |
| `--language <l>`         | all      | chinese / english / japanese / korean / all                              |
| `--format <f>`           | wem      | wem / wav / mp3 (wav/mp3 require `vgmstream-cli`)                        |
| `--block <b>`            | all      | all / audio / initialaudio / auditaudio / voice / hotfixaudio / nonvoice |
| `--vgmstream <path>`     | auto     | Path to `vgmstream-cli` (auto-detected)                                  |
| `--ffmpeg <path>`        | auto     | Path to `ffmpeg` (auto-detected, for MP3)                                |
| `--mp3-bitrate <kbps>`   | 192      | CBR bitrate (8-320)                                                      |
| `--mp3-quality <q>`      | none     | VBR preset: best/high/medium/low/minimum or 0-9                          |
| `--threads N`            | CPU      | Parallel decode threads                                                  |
| `--skip-unmapped`        | false    | Only export resolved `AudioDialog` paths; skip PLUG                      |
| `--audio-filter <regex>` | none     | Case-insensitive filter on mapped paths; skips unmapped and PLUG         |
| `--operator-only`        | false    | Shorthand for `--audio-filter 'Characters/chr_\d+'`                      |
| `--base-vfs <path>`      | none     | Fallback StreamingAssets for missing `AudioDialog` table                 |

---

### 4. Video (`video`)

```bash
# All video blocks (Video + AuditVideo): 464 USMs → 464 MP4s (~23s)
endfield-dump video --vfs ./StreamingAssets --out ./video --format mp4 --block all --threads 16
```

Uses `ffmpeg` stream copy for MPEG-2 video + HCA/ADX audio without re-encoding.

| Option            | Default  | Description                          |
| ----------------- | -------- | ------------------------------------ |
| `--vfs <path>`    | required | StreamingAssets directory            |
| `--out <dir>`     | required | Output directory                     |
| `--format <f>`    | mp4      | mp4 (USM→MP4 via ffmpeg) / usm (raw) |
| `--block <b>`     | all      | all / video / auditvideo             |
| `--ffmpeg <path>` | auto     | Path to ffmpeg (auto-detected)       |
| `--threads N`     | CPU      | Parallel conversion threads          |

---

### 5. Tables & Lua Scripts (`dump`)

```bash
# SparkBuffer → JSON (./out/Table/<TableName>.json, 629 files)
endfield-dump dump --vfs ./StreamingAssets --out ./out --block Table

# Auto-decrypted Lua scripts
endfield-dump dump --vfs ./StreamingAssets --out ./out --block Lua
```

```text
endfield-dump dump --vfs <streaming_assets_path> --out <dir> [--block <type>...] [--threads N]
```

Performs Stage 1 VFS decryption to disk: `Table` blocks decode to JSON, `Lua` blocks decrypt automatically, and all other blocks write raw decrypted payloads. Omit `--block` to dump all dumpable block types.

---

### 6. Original-Path Non-Media Assets (`original`)

```bash
# First two Bundle sources in source-path order
endfield-dump original --vfs ./StreamingAssets --out ./original-sample \
    --block Bundle --limit 2 --threads 1

# All available supported blocks (lean output)
endfield-dump original --vfs ./StreamingAssets --out ./original --threads 4

# Single exact source with serialized .raw object bytes
endfield-dump original --vfs ./StreamingAssets --out ./original-raw \
    --source Bundle/Data/Bundles/Windows/main/3b7bfa16963dba2ba14f1976.ab --raw
```

Bundle names vary by game version; use `list --list-files` or `list --json` to locate exact `Block/source_path` identities (`--source` is case-sensitive and repeatable).

In Unity bundles, `Texture2D` is decoded to PNG, renderable `Mesh` to OBJ, and `TextAsset` to raw bytes, with the converted extension appended (e.g., `texture.tga.png`). Material texture slots and Mesh auxiliary data (including skin/bind-pose fields) are written to `.Material.json` / `.Mesh.json`. Shaders also emit `.Shader.json` (properties, keywords, LOD/chunk info, conversion status); where supported, `.shader.txt` is diagnostic converter output, **not** original shader source. Streamed or unsupported shaders remain unresolved (use `--raw` to retain serialized bytes; see [docs/vfx-export.md](docs/vfx-export.md)).

Subassets are written under `.subassets/<Type>/...`; objects without a resolved path are written under `_unmapped/...`. Other supported VFS files keep their source paths, and only `.lua` files are decrypted/normalized.

Every processed object is recorded in `_index.jsonl` (source bundle, serialized file, path ID, class ID, source offset/size, output paths, status). `source_offset` is relative to the decompressed serialized file, not the outer bundle/chunk. `indexed` indicates no separate decoded file was written; empty textures and non-renderable meshes may be marked `raw_only` (which does not imply a `.raw` file was written). Failures are recorded as `decode_error` or `error` and return a nonzero exit code.

| Mode          | Additional output                                     | Material/Mesh details                                               |
| ------------- | ----------------------------------------------------- | ------------------------------------------------------------------- |
| Default       | Decoded files + `_index.jsonl`                        | `.Material.json` / `.Mesh.json` / `.Shader.json` via `details_path` |
| `--raw`       | Exact serialized `.raw` objects                       | Same as default, linked via `details_path`                          |
| `--metadata`  | Per-object `.metadata.json`                           | Stored in metadata's `details` field                                |
| `--resources` | Embedded streams in `_resources/` + resource metadata | Same as default unless `--metadata` is also set                     |
| `--full`      | `--raw` + `--metadata` + `--resources`                | Stored in metadata's `details` field                                |

Flags can be combined. Shared resource streams preserve non-media bytes and offsets, with known audio/video ranges zero-filled and documented in resource metadata. Audio/video blocks, media objects, and classified Table/JsonData blocks are excluded from `original`. Each run replaces `_index.jsonl` while leaving prior files in place; use a fresh `--out` directory when changing options.

| Option                         | Default                | Description                                                                            |
| ------------------------------ | ---------------------- | -------------------------------------------------------------------------------------- |
| `--vfs <path>`                 | required               | StreamingAssets directory                                                              |
| `--out <dir>`                  | required               | Output directory; `_index.jsonl` is replaced each run                                  |
| `--block <type>`               | all supported, present | Repeatable; missing explicitly requested block is an error                             |
| `--source <Block/source_path>` | none                   | Repeatable exact source identity; cannot combine with `--bundle-name` or `--limit`     |
| `--bundle-name <regex>`        | none                   | Case-insensitive source-path filter; requires explicit Bundle and/or InitialBundle     |
| `--limit N`                    | all                    | Positive source count in identity order; requires explicit Bundle and/or InitialBundle |
| `--threads N`                  | min(CPU, 4)            | Stage 1 workers; scaled down by memory budget                                          |
| `--max-memory-gb N`            | 4                      | 0.25–128 GiB worker/parser budget (not a hard RSS cap)                                 |
| `--scratch <dir>`              | system temp dir        | Parent of a unique temporary export directory                                          |
| `--raw`                        | false                  | Write serialized `.raw` objects alongside decoded output                               |
| `--metadata`                   | false                  | Write per-object `.metadata.json`; moves Material/Mesh details into metadata           |
| `--resources`                  | false                  | Extract embedded resource streams + metadata (media ranges zero-filled)                |
| `--full`                       | false                  | Enable `--raw`, `--metadata`, and `--resources`                                        |
| `--shader-index`               | false                  | Emit shader index details                                                              |
| `--shader-program`             | none                   | `<platform-index:blob-index>` with `--shader-path-id` and `--shader-lod`               |
| `--shader-compile-probe`       | false                  | Probe shader compilation (`--shader-probe-material`, `--shader-probe-*`)               |

---

### 7. VFS Index & Bundle Inspection (`list` / `inspect`)

```bash
# List BlockTypes or emit machine-readable index metadata
endfield-dump list --vfs ./StreamingAssets
endfield-dump list --vfs ./StreamingAssets --block Bundle --json > bundle-index.json

# Inspect bundle internal object distribution or export matching references
endfield-dump inspect --vfs ./StreamingAssets --limit 50
endfield-dump inspect --vfs ./StreamingAssets --skip 10 --limit 2 \
    --names 'M_ui_.*' --manifest ./inspect-matches.json
```

```text
endfield-dump list    --vfs <streaming_assets_path> [--block <type>...] [--list-files | --json]
endfield-dump inspect --vfs <streaming_assets_path> [--limit N] [--skip N] [--min-size N] [--names <regex>] [--manifest <json>]
```

* `list --json` reads block indexes only and outputs schema 1 JSON in stable order without version numbers or encrypted headers. Every selected block must exist; pass `--block` to avoid requesting absent optional blocks. `--json` cannot be combined with `--list-files`.
* `inspect` sorts bundles by descending size before applying `--skip` (default `0`) and `--limit` (default `1`). `--names` is a case-sensitive regex; combine it with `--manifest` to emit matching named objects, container paths, and material references as a JSON array.

## Validation

```bash
dotnet run --project AnimeStudio.Endfield.Tests/AnimeStudio.Endfield.Tests.csproj -c Release
```

For installed-data audio checks, the `original`-export smoke test, and `ENDFIELD_DEBUG=1` usage, see [docs/validation.md](docs/validation.md).

## Performance

Processes **257k bundles** end-to-end in **~9 min** (~70× faster than upstream `AnimeStudio.CLI`) without OOM. Full benchmarks and optimization breakdown: [docs/performance.md](docs/performance.md).

## Known Limitations

* **Character & AnimationClip export**: [`model`](docs/character-export.md) exports rigged FBX, decoded ACL bone/morph keyframes, and PNG textures on Windows x64. Custom game shaders and procedural Animator/gameplay parameters must be reconstructed in the target 3D tool; source material slots and unsupported binding classes are recorded in reports.
* **Streamed PC scene export**: [`scene`](docs/scene-export.md) reconstructs static LOD0 mesh placements as FBX with material and PNG sidecars (verified on the character training room).
* **Mesh export**: `original` exports renderable geometry as OBJ with auxiliary mesh data in JSON; it does not reconstruct a full FBX, rigged scene, or Unity project (empty/baked collision representations are recorded separately).
* **Platform support**: Supported on Windows x64 (`Texture2DDecoder.Windows` + `Ooz.dll` bundled; audio/video require Windows builds of `vgmstream-cli` and `ffmpeg`) and Linux x64. macOS is untested.

## License

Released under the [MIT](LICENSE) license.
