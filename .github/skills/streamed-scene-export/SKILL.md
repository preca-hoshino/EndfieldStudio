---
name: streamed-scene-export
description: Locate and validate Endfield PC scene geometry when gameplay map IDs, streamed placement chunks, and Unity asset paths differ.
---

# Streamed scene export

1. Start with `DungeonTable` or the relevant level table. Follow the gameplay map ID into `assets/beyond/dynamicassets/gamedata/mapconfig/<map-id>.json`, then use the directory in `streamingMapConfigPath` as `scene --scene-id`. For example, `dung_pelica_chartrain01` maps to `base01_dg002`, whose **art streaming ID** is `base01_lv002`. Searching for `base01_dg002.unity` does not locate the room geometry.
2. Check both installed VFS layers with `scene --vfs <Persistent> --base-vfs <StreamingAssets> --scene-id <id> --out <dir> --list`. A `Persistent` index can list files whose physical chunks only exist in the base installation. Inspect `selection.json` before changing extraction code.
3. For static placement failures, trace `InitChunkData` (size-prefixed LZ4Inv), ECS entity ID to component row, and `StringPathHash.bin` to the exact manifest mesh subasset. The world-matrix column is not the bounds center; the serialized submesh index, not descriptor order, determines which triangles receive a material.
4. Validate the exported FBX with `tools\validate_scene_fbx.py` under Blender. Compare both raw FBX triangles and imported geometry: Blender can remove duplicate faces without indicating that the exporter omitted source triangles.

## Learnings

- Create the FBX material, normal, tangent and vertex-color elements before extra UV layers. With the bundled writer, creating materials after UV1 can leave layer 0 with `NoMappingInformation` and put `ByPolygon` on a later layer without a `Materials` array. Verify layer 0's actual per-face indices and the imported polygon assignments, not just the triangle total or listed materials; the synthetic FBX fixture in the documentation exercises this.
- If `StringPathHash.bin` fails the legacy alignment check, inspect its first two little-endian words before changing the scene ID or VFS overlay. When the string section starts at `8 + 24 * count`, skip the `count` 8-byte bucket entries after the header and read the following 16-byte hash records. Their string offsets are still relative to the start of the string section. Check this formula before the legacy alignment test because it can also hold for a 16-byte-aligned section.

- A material requesting UV1 on a UV0-only FBX does not necessarily indicate missing export data. Check the actual input signature and vertex buffer slot/offset, compare Post-VS UVs against FBX vertices, and read the material UV scale/offset. For the `base01_lv002` central steel floor, the game aliases `TEXCOORD1` to `TEXCOORD0` and still applies 2×2 tiling to both base and normal; do not synthesize a second unwrap or copy the FBX Mapping node's reciprocal scale.

See [scene export documentation](../../../docs/scene-export.md) for commands, expected files, and supported scope.
