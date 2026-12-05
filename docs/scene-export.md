# Streamed scene export

`endfield-dump scene` reconstructs static PC mesh placements from Endfield's streamed scene data. It does not require a packaged `.unity` scene or use `model`'s character-root selection. FBX writing uses the bundled Windows x64 exporter. `--list` only resolves inputs and writes `selection.json`.

## Character training room

In the verified install, the `dungeon_chartutorial` entries in `DungeonTable` (for example, `dung_pelica_chartrain01`) share gameplay map `base01_dg002`. Its map config points to `base01_lv002/base01_lv002_art_streaming.asset`. Use **`base01_lv002`**, the PC streaming directory, not `base01_dg002`, the gameplay map ID.

```powershell
$game = 'C:\Path\To\Endfield Game\Endfield_Data'
$dump = '.\AnimeStudio.Endfield.Cli\bin\Release\net9.0\endfield-dump.dll'
dotnet build .\AnimeStudio.Endfield.Cli\AnimeStudio.Endfield.Cli.csproj -c Release
dotnet $dump scene --vfs "$game\Persistent" --base-vfs "$game\StreamingAssets" `
    --scene-id base01_lv002 --out .\ExtractedAssets\Scenes\base01_lv002-materials-fixed
```

Use `--vfs "$game\StreamingAssets"` alone for a base-only install. With both layers, the VFS overlay prefers the newest index and resolves unchanged chunks from either physical layer. Append `--list` to check chunk paths, bundle dependencies, and unresolved assets before exporting. Keep the FBX and PNG sidecars together; use a fresh output directory for a different scene or game snapshot.

| Output | Contents |
| --- | --- |
| `scene.fbx` | Static meshes, with scene/chunk/entity grouping and world placements in meter-scale units |
| `scene-report.json` | Entity IDs, original Unity matrices, source mesh/material paths, submesh indices, and geometry counts |
| `materials.json`, `*.png` | Unity material parameters, texture slots, and decoded images; only standard channels map directly to FBX |
| `selection.json` | Input chunks, resolved hash-to-path mappings, bundle closure, and missing inputs |

The static path reads `InitChunkData_*.bytes`, joins ECS component rows by entity ID, takes the first LOD's draw descriptors and their explicit submesh indices, and resolves references via `StringPathHash.bin` and `BundleManifest`. Both the legacy flat hash table and the newer bucketed table are supported. It does not reconstruct dynamic spawns, gameplay logic, colliders, lights, effects, or the game's custom shaders. This is an export of the static scene geometry, not a pixel-matched replica.

## Validation

```powershell
blender -b --factory-startup --python-exit-code 1 -P .\tools\validate_scene_fbx.py -- .\ExtractedAssets\Scenes\base01_lv002-materials-fixed
```

The validator checks the FBX's layer 0 material mapping, including array length and references to node-local material slots. Triangle totals alone cannot detect a missing material partition. Older exports could lose these assignments on meshes with multiple UV sets; rebuild the CLI and export to a fresh directory rather than reusing the old FBX.

The earlier `base01_lv002` export used 4 init chunks and 123 bundles: 83 placements, 104 mesh nodes, 141 source submeshes, 72,177 FBX triangles, 39 materials, and 74 PNGs. Blender 5.3 imported all placements and mesh nodes, retaining 71,829 faces after removing 348 duplicates. Those geometry counts do not imply that the older FBX preserved its material partitions.

### Polygon material regression fixture

This test uses generated meshes and requires no game data. It verifies the same FBX writer as `scene`, then checks actual face materials and UV sets in Blender.

```powershell
$fixture = Join-Path $env:TEMP 'endfield-scene-material-fixture.fbx'
dotnet run --project .\AnimeStudio.Endfield.Tests\AnimeStudio.Endfield.Tests.csproj -c Release -- --fbx-fixture $fixture
blender -b --factory-startup --python-exit-code 1 -P .\tools\validate_scene_fbx.py -- --fixture $fixture
```
