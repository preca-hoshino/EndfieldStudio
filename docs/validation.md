# Validation & Smoke Tests

## Regression Suite

```bash
dotnet run --project AnimeStudio.Endfield.Tests/AnimeStudio.Endfield.Tests.csproj -c Release
```

Covers embedded WEM offsets, PLUG preservation, named-audio filtering, `BundleManifest` path resolution, `original` export modes/options, OBJ geometry, resource stream redaction, short resource streams, VFS decompression bounds, and v4/v5 indexes.

### Optional Audio Check (against installed game data)

```bash
dotnet run --project AnimeStudio.Endfield.Tests/AnimeStudio.Endfield.Tests.csproj \
    -c Release -- --vfs ./StreamingAssets
```

Requires an `Audio` block with embedded bank media and unencrypted outer VFS entries for streamed-package header checks.

## `original` Export Smoke Test

Verified on a `codeVersion 5` snapshot (2026-10-20; substitute equivalent bundle paths if your build differs):

```bash
dotnet AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll original \
    --vfs ./StreamingAssets --out ./smoke-default --block Bundle \
    --source Bundle/Data/Bundles/Windows/main/3b7bfa16963dba2ba14f1976.ab \
    --source Bundle/Data/Bundles/Windows/main/f3a8ef9d8191bb91623cd9ff.ab \
    --threads 1 --max-memory-gb 1
```

Re-run with `--out ./smoke-raw --raw` to check additive raw output. Both runs exported 2 bundles / 4 objects with zero failures:

* `M_ui_2d_regionmap_mist`: 13 texture slots, 124 float properties in material JSON.
* `S_fx_pian_01`: 4 vertices, 2 triangles in OBJ with valid indices.
* Material/Mesh JSON and OBJ outputs are byte-identical between default and `--raw` modes; `.raw` sizes match `_index.jsonl` source sizes.

Set `ENDFIELD_DEBUG=1` to print full exception stacks when the CLI top-level handler catches an error.
