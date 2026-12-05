# Visual effects export

For 祀's summon (墨魉/Ayao) and signature greatsword (玉中身), use the same
[PowerShell workflow](../tools/export_characters.ps1) as for model export:

```powershell
# Export models, split skeletal motions and effects into a fresh directory.
pwsh -File tools/export_characters.ps1 -Character Si -Parts SummonAndWeapon -IncludeEffects -OutputRoot ./ExtractedAssets/Si-full

# Add only the effects to the default Si-SummonAndWeapon output.
pwsh -File tools/export_characters.ps1 -Character Si -Parts Effects
```

The three effects destinations must be absent or empty. Existing model and
animation files are not touched by `-Parts Effects`. For a repeated export,
use a new `-OutputRoot`. Supply `-GamePath` for a non-default installation.

- `特效/墨魉/vfx-report.json`: plunging-attack crack and trails, light and
  dissolve assets, the interaction effect, projectile configs and the shared
  hit/trail prefabs named by those configs. The particle input meshes are OBJ
  files. The two custom trails in the plunging-attack start prefab have null
  mesh references in the source; their curves and materials are exported, not
  turned into empty FBXs.
- `特效/玉中身/源数据/vfx-report.json`: normal/refined blade FX layers,
  weapon-deco materials and the separate flash prefab. The sword FBXs also
  contain their two physical FX mesh layers.
- `特效/玉中身/闪光/P_fxgp_wpn_claym_0018_01_2z/model.fbx`: standalone
  flash geometry, with a PNG and material/renderer sidecars alongside it.

## Generic CLI

```powershell
dotnet --roll-forward Major AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll vfx `
  --vfs '<game>/Endfield_Data/Persistent' `
  --base-vfs '<game>/Endfield_Data/StreamingAssets' `
  --out './ExtractedAssets/MyEffect' `
  --asset-path '/effects/prefabs/p_fxbat_jsspsi_air_atk_start_01_crack\.prefab$'
```

`--asset-path` matches manifest paths, loads the direct bundle dependency
closure transitively, then starts the export at matching container entries.
Use an empty destination; `--list` writes only `selection.json`. For links stored
as names rather than Unity object pointers (such as the shared projectile
prefabs above), include those paths explicitly in the selection regex.

Start with `vfx-report.json`. Its `roots` map original asset paths to prefab or
config object identities. Its `objects` map the pair `(SerializedFile, PathId)`
to JSON metadata and optional PNG, OBJ or RAW payloads. Path IDs in the index
and resolved reference records are decimal strings to avoid loss of 64-bit
precision. Mesh sidecars retain source UV channels, tangents and vertex colors;
OBJ coordinates are X-mirrored and have reversed triangle winding relative to
Unity. Transform values and the extra vertex attributes use source coordinates.
RAW sidecars contain exact serialized object records, not standalone Unity
bundles or source shaders; streamed resources are not automatically copied as
RAW. Material texture slots contain the texture reference, UV scale and offset.
When the shader pointer resolves to a parsed shader, material `details` also
includes `scalar_pass_states` keyed by subshader, LOD and pass. It distinguishes
material overrides, shader defaults, literals and unresolved values. It does not
select variants or model runtime changes. `d3d11_keyword_candidates` compares
valid material keywords to the serialized D3D11 player rows. It reports all
closest matches and their extra keywords, without choosing runtime keywords
or claiming a candidate was used in-game.
Shader metadata includes parsed properties, keywords, LOD/pass structure, chunk
indices and a `conversion_status`. When the legacy converter succeeds, a
`.shader.txt` diagnostic is included; it is not a valid source shader and may
contain disassembly or conversion errors. An `unsupported` or `error` result
is also reported in `warnings`, while the serialized `.raw` remains available.

For example, the installed PC `HGRP/Effect/VFXBaseV2` sample contains an
8-byte `HGSCLRU` marker, tables and an external `.resS` resource reference,
not the inline legacy program data needed by the existing converter. Its 98
indexed segments decompress as Zstandard; the D3D11 segments contain DXBC
records. The archive parses the reference and range tables but does **not**
yet reconstruct the GPU programs or export a Unity-compatible shader.
The HGSCLRU table layout was informed by the MIT-licensed
[endfield-animestudio implementation](https://github.com/Personal-Stuffs-johnmart19/endfield-animestudio/commit/167dcc2f56aa50c3ec9f408fa841bffe37ff40dc).
The compressed streams and game assets are not included in this project.

Export success means the selected roots were archived and the supported inputs
were decoded or explicitly classified. It does **not** mean Unity scripts and
shaders were recreated. Check `unresolved_references` and `warnings` in the report
for unavailable objects and runtime components preserved without a TypeTree.
Particle emission, moving trails, billboard behavior, shader UV animation,
blend modes and dissolve need to be rebuilt or baked in the target application.
The archive is not an importable Unity project, and FBX does not play those
effects on its own.
