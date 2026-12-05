# Game shader export: iterative plan

Goal: project code exports readable Unity ShaderLab/HLSL which imports and works
in a normal, explicitly identified Unity render pipeline. A compiled game
shader is not its original source; decompilation and runtime-dependent inputs
must be reconstructed and validated, not represented as lossless recovery.

Each iteration adds a bounded capability, a synthetic regression fixture, a
real installed-data test, and explicit diagnostics for unsupported inputs. Do
not label metadata, DXBC disassembly, untranslated stages or placeholders as a
usable `.shader`.

1. **Streamed bytes:** parse HGSCLRU resource ranges, locate the exact resource,
   validate bounds and stream Zstandard segments under a memory budget. Prove
   hashes and record counts with a real game shader; test invalid ranges,
   resource absence, decompression errors and budgets.
2. **Programs and variants:** parse Endfield records and DXBC/SPIR-V payloads;
   preserve keyword, platform, pass, LOD, blob and parameter indices. Account
   for `m_PlayerSubPrograms`, stripped variants and missing dependencies.
   Compare decoded identities to source ranges; no guessed mappings.
3. **ShaderLab generation:** translate supported GPU stages to HLSL, assemble
   compatible vertex/fragment interfaces, resources, properties, render state,
   passes and keyword guards. Include and document third-party notices and
   license obligations. Emit a machine-readable coverage/error report and fail
   closed for incomplete stages, unsupported instructions or missing bindings.
4. **Unity acceptance:** create a clean standard Unity project with an explicit
   Unity version and pipeline; import every claimed shader and compile relevant
   platforms/passes/keywords. Record compile failures and omissions. Establish
   representative material/texture inputs and compare rendered frames with a
   reference; compile success alone does not establish equivalence.
5. Extend coverage iteratively to additional shaders, render pipelines and
   platforms using the same tests. Provide reproducible project CLI commands;
   external tools may inform the implementation but the project itself must
   perform final exports.

Current evidence: VFXBaseV2 has two HGSCLRU platform tables, 58 + 40 Zstandard
segments and 5,908 records. The project segment and record readers validated
3,064 DXBC and 3,064 SMOL-V snippets. A conservative, uniquely matched
parameter parser recognizes descriptor sets in all 2,844 other records and
constant-buffer/resource tables in 1,184; other layouts remain explicitly unresolved.
Resource-table names, kinds and raw words are preserved in the index, without
claiming their packed fields identify DXBC registers.
Keyword parsing, parameter bounds and DXBC container/stage detection have
synthetic regression tests. The CLI links streamed variants and can generate
opt-in D3D11 compile probes, but does not yet provide a supported Unity shader
export. The original game render pipeline and runtime uniforms are not
automatically available in a standard Unity project.

## Handoff: completed and remaining

- **Done:** VFX archive and shader diagnostics, streamed bytecode extraction,
  variant and binding evidence, opt-in ShaderLab generation, and Unity/native
  test harnesses. Representative probes compile in Unity 2022.3.62f3 /
  Built-in / D3D11. Blob 1432 matched both native reference targets for an
  archived-geometry/textured fixture with synthetic runtime inputs.
- **Not done:** comparable rendering of an actual game draw; complete runtime
  matrix, per-draw, global, texture and sampler bindings; instancing and full
  pass/MRT state; an import-and-render workflow without diagnostic bindings;
  decoder provenance, redistribution terms and supported instruction coverage.
- **Next:** use the fixture harness to verify shadow-dependent draws against
  unmodified 1423 DXBC, and keep that result separate from game-frame acceptance.
  `validate_unity_shader.py --shadow-texture _MainTex --expect-center-rgba 00FF00FF`
  passed with `fixtures/ComparisonSampler.shader` in the Unity environment above.
  This option binds a synthetic 4×4 comparison-depth texture cleared to 0.5;
  it does not recover `_ASMShadowmapTex` or validate the 1423 draw.

For inspection, run `original` with `--shader-index` against a bounded source.
The optional `.shader-index.json` records program hashes, bytecode stage, record
indices and the serialized pass/keyword/parameter group identities. It is
analysis metadata, **not** a shader. An index failure makes the command fail.
On VFXBaseV2, all 3,064 player entries reference a matching platform record and
parameter index; DXBC program records contain both vertex and fragment snippets
even though the containing serialized program is named `progVertex`. The index
therefore calls that field `SerializedStage` and does not conflate it with the
actual snippet stage. To capture compiled stage bytes for diagnostics, select
exactly one source, shader path ID, LOD, platform index and blob index, e.g.:

```powershell
endfield-dump original --vfs '<game>/Endfield_Data/StreamingAssets' --out ./shader-stage `
  --source 'InitialBundle/Data/Bundles/Windows/initial/e9dd0a379806dc341a764f33.ab' `
  --shader-path-id -1430105248647086886 --shader-lod 600 --shader-program 0:1422
```

Source identities and IDs vary by version. The `.dxbc`/`.smolv` and
`.program.json` outputs are compiled-stage diagnostics, not Unity shaders.
An absent target is an error, not a successful empty export. For DXBC SM5.0,
`stages[].DxbcBindings` inventories basic `b`, `t` and `s` declarations directly
from instructions, including constant-buffer row counts and declaration control
bits. Typed, raw and structured `t` resources are distinguished; structured
resources also report their byte stride. `partial_sm50` still omits other
forms (such as UAVs) and does not resolve names, sampler state or runtime
bindings. On VFXBaseV2 blob 1422, vertex `t0` is structured with a 16-byte stride,
whereas fragment `t0` is typed. Likewise, `b0` has 2 rows in the vertex stage and
28 in the fragment stage. Matching by register number alone across stages is
invalid. Blob 1423 declares comparison sampler `s2` in the fragment stage; this
does not identify its filter, addressing or comparison function.

When a selected D3D11 program has exactly one serialized parameter index
for its LOD, `inferred_binding_candidates` compares its same-platform descriptor
rows against the DXBC stage declarations. This tests the hypothesis that the
most significant packed-binding byte is the vertex slot and the next byte is
the fragment slot (FF means absent). Candidates must also match descriptor kind
and cannot be smaller than the declared constant buffer when a size is known.
No name is assigned if there are multiple candidates. In blobs 1422, 1423 and
1425, each inventoried declaration had one candidate; for example, 1423 fragment
s2 matched s_linear_clamp_compare_sampler. These names are still hypotheses,
not proof of sampler state, buffer layout, or runtime bindings.

The selected program's `variant_references` links it to serialized subshader
and pass indices in `.Shader.json`. Pass metadata retains `serialized_state`
verbatim, including property-backed values, separate render-target blending,
and tags. For blob 1422, the referenced pass is `ForwardOnly` at LOD 600;
`_ZTest`, `_ZWrite`, `_CullMode`, and blend factors are property references,
not their accompanying numeric zeroes. The original `RenderPipeline` tag is
`HGRenderPipeline`. A Built-in export must explicitly adapt pipeline routing
and resolve material-backed state rather than copying the tag or using the
numeric fields as defaults. `scalar_state_defaults` in `.Shader.json` now
resolves depth, cull, alpha-to-coverage and blend fields against shader
properties. Blob 1422's pass reports `_ZTest=4`, `_ZWrite=1`, `_CullMode=2`
and target 0 blend factors `1, 0` as shader defaults. The `<noninit>` blend-op
marker remains unresolved rather than being interpreted as an enum. The
resolver also runs in the `vfx` archive with the material property sheet and
its exact resolved shader pointer. In the real crack prefab from StreamingAssets,
all eleven VFXBaseV2 materials set `_ZWrite=0` for the LOD 600 pass, overriding
the shader default of `1`. `M_fx_jsspsi_attack_tt_510` uses target 0 factors
`1, 10`, while `M_fx_jsspsi_attack_tt_521` uses `2, 0`. This resolves serialized
scalars only; it does not account for runtime changes. The `vfx` archive also
reports `d3d11_keyword_candidates`: per serialized subshader/LOD/pass/stage,
keep the rows containing every valid material keyword and the fewest extra
keywords, retaining ties. On the same prefab, the closest LOD 600/pass 0 rows
for `M_fx_jsspsi_attack_tt_510` and `M_fx_jsspsi_attack_tt_521` were blobs
1432 and 1574 respectively, both requiring the additional `HG_ENABLE_MV` keyword.
This is a candidate list, not proof of which program the runtime selects.

`HgShaderLabProbe.AssembleWithMaterialState` now accepts the resolved scalar
state to emit `ZTest`, `ZWrite`, `Cull` and separate RGB/alpha `Blend 0` factors.
It rejects missing or invalid inputs for those commands. Probes for blobs 1432
and 1574, paired with the corresponding materials above, passed forced
compilation in Unity 2022.3.62f3 Built-in / D3D11. This is only a diagnostic
subset: the second render target, blend operations, stencil, and runtime
resource bindings are not reconstructed or render-tested.
ShaderRipper (Apache-2.0) and endfield-animestudio (MIT) are useful references;
their outputs are not by themselves evidence of game-compatible rendering.

A bounded experiment at ShaderRipper commit `ac195ce1bfa73bdb93872570a0f0d7e9058be053`
translated one VFXBaseV2 DXBC vertex/fragment pair with synthesized pass state
and no recovered bindings. The generated file was imported into Unity 2022.3.62f3
Built-in pipeline; a forced D3D11 `Material.SetPass(0)` compilation reported
`invalid subscript 'y'` at generated line 585. `Shader.isSupported` and
`Material.SetPass` alone both returned true despite that compiler error. The
experiment is not project export or evidence of functional shader output:
actual properties, bindings, render state and runtime globals were absent.
Always force compilation and inspect `ShaderUtil.GetShaderMessages`; treat any
compiler error as failure, and separately test visual equivalence.

`tools/validate_unity_shader.py` automates this isolated Built-in pipeline smoke
check. It creates and removes a temporary Unity project, compiles each active
pass for the default keywords on one explicitly selected API, checks the Unity
version and graphics device, and writes a report and editor log:

```powershell
python tools/validate_unity_shader.py --unity '<Unity>/Editor/Unity.exe' `
  --unity-version 2022.3.62f3 --shader '<standalone.shader>' --graphics d3d11 `
  --report './shader-validation.json' --log './shader-validation.log'
```

It copies only the shader itself; non-built-in include files or packages are not
provided. It does not exercise inactive SubShaders, keyword variants, pipeline
packages or other APIs. For shaders designed for a fullscreen blit, optionally
pass `--expect-center-rgba 4080BFFF` with
`--shader tools/unity_shader_validation/fixtures/ConstantColor.shader`. Unity
blits a white input into a linear RGBA8 target with pass 0 and compares the
center pixel within 2 byte values per channel. A deliberately wrong expected
color must fail even when the shader compiles. Repeat `--texture PROPERTY=path.png`
for named 2D inputs; these PNGs are imported as linear, uncompressed test data,
not with the original game texture settings. `bound_textures` lists the assignments.
The `TextureColor.shader` fixture sampled an assigned `_MainTex` and passed the
pixel check; an undeclared property was rejected. The generated VFXBaseV2 1432
probe also compiled with four PNGs from the real material archive assigned to
`_MainTex` and `_SampleTex0`–`_SampleTex2`; no game-specific draw was checked.
To test explicit constant-buffer input, repeat `--constant-buffer NAME=file.bin`
with `--expect-center-rgba`. Each file supplies 1–4096 raw 16-byte rows in
little-endian order. The tool submits bytes by HLSL cbuffer name to the Unity
material; it does not infer names, register mappings, or game runtime values.
`submitted_constant_buffers` records submissions, not proof of consumption.
For the `ConstantBufferColor.shader` fixture, generate two rows with
`python -c "import struct; open('colors.bin','wb').write(struct.pack('<8f',0,0,0,0,.25,.5,.75,1))"`
and test `--constant-buffer ProbeColors=colors.bin --expect-center-rgba 4080BFFF`.
Unity 2022.3.62f3 / Built-in / D3D11 passed with `ProbeColors` and failed the
pixel check with `WrongBuffer` using the same bytes.
For a deterministic geometry test, pass `--mesh` with a JSON file containing
`positions` (`x/y/z` objects), `triangles` (zero-based indices), and optional
per-vertex `colors`, `uv0`, `uv1`, and `uv4` (`x/y/z/w` objects). With
`--expect-center-rgba`, the harness draws pass 0, submesh 0 into the test target
with identity transforms. `MeshColor.shader` with `MeshColor.json` in
`tools/unity_shader_validation/fixtures/` passed at `4080BFFF` on Unity
2022.3.62f3 / Built-in / D3D11, using both vertex color and `TEXCOORD4`.
Add `--expect-rt1-rgba BF4080FF` to check a second RGBA8 target in the same
mesh draw. The `MeshMrt.shader` fixture with `MeshColor.json` passed with
`--expect-center-rgba 4080BFFF`; deliberately changing only the RT1 expectation
failed while RT0 still passed. This validates independent `SV_Target0` and
`SV_Target1` readback, not the game's motion-vector format or blending.
The harness does not synthesize skinning attributes or a game camera.

A separate `StageBufferMesh.shader` fixture shares register `b0` across stages,
with distinct names and sizes. Using `MeshColor.json`, submit floats
`[0.25, 0.5, 0, 0]` as `EndfieldProbe_vertex_b0` and two rows
`[0, 0, 0, 0, 0, 0, 0.75, 1]` as `EndfieldProbe_fragment_b0`. The expected
center pixel `4080BFFF` passed in Unity 2022.3.62f3 / Built-in / D3D11, so a
shared slot number alone does not prevent independent stage buffer binding.

The first dual-target draw of the unmodified CLI-generated VFXBaseV2 1432
probe used the archived material buffers and four textures, with synthetic
transforms, other runtime rows and a triangle. Both pixels stayed at the red
clear color, even after reversing winding. In a temporary isolation copy,
disabling culling and depth rejection did not change that result; additionally
forcing clip-space position from the input triangle changed RT1 while RT0
remained at the clear color. This narrows investigation to the vertex position
path or its inputs, without proving which field is wrong or validating fragment
colors. No forced-position change was applied to the project exporter.

A follow-up draw used the **unchanged** CLI-generated shader. The initial
synthetic fixture put the camera at `(0,0,2)` and mesh at `z=0.5` but used an
identity projection for a camera-relative position. The vertex HLSL subtracts
camera position before evaluating the projection at vertex `b1` rows 32–35;
that leaves `z=-1.5` in the initial fixture, outside D3D11's clip-depth range.
Changing only row 35 in the fixture buffer from `(0,0,0,1)` to `(0,0,2,1)`
and using the reversed triangle winding (`0,2,1`) produced RT1 `27DBFF00` in
Unity 2022.3.62f3 / Built-in / D3D11. With the same draw, RT0 tracked the
background (`FF0000FF` on red and `000000FF` on black). This establishes
rasterization and an RT1 write with synthetic inputs, not correct game output.
In particular, a nonzero RT1 pixel is not proof of valid game motion vectors.
Setting `_perObjOpacity` to 1 at byte 584 of both diagnostic material inputs did
not change the center pixels. A temporary copy with RT0 blending replaced by
`Blend 0 One Zero, One Zero` read back `00000000` on RT0 and `27DBFF00` on RT1:
this is consistent with zero RT0 source color/alpha for those inputs, not just
an issue with the configured blend factors. That copy is not exported.
The CLI now records `UnmappedZeroFill` byte ranges separately from recognized
fields with missing values. For 1432, both stage material buffers have 240
unmapped bytes, including offsets 0–55, so these gaps cannot be assumed to be
padding. The probe now reports `translated_constant_buffer_accesses` and
`StaticReadOffsetsInUnmappedZeroFill`. For 1432, the translated vertex and
fragment stages reference 16 and 17 distinct unmapped 4-byte component offsets,
respectively. The fragment offsets include 0, 4, 8 and 12 (the entire first row).
These are lexical HLSL observations, not reachability or original DXBC proof;
nonliteral or unrecognized accesses are flagged separately.

The translated fragment multiplies vertex color by material `b3[4].xyzw`
and `b3[1].zzzw` before multiplying by `_MainTex`. Both factors land entirely
in unmapped zero-filled bytes. Keeping the corrected projection and triangle,
we varied only the fragment input and textures in a temporary RT0 overwrite
probe (`Blend 0 One Zero, One Zero`):

| Fragment input | Textures at the test UV | RT0 | RT1 |
| --- | --- | --- | --- |
| Unchanged partial buffer | Four opaque white PNGs | `00000000` | `27DBFF00` |
| Offsets 24–31 and 64–79 set to float `1` | Four archived PNGs | `000000FF` | `27DBFF00` |
| Same synthetic buffer patch | Four opaque white PNGs | `FFFFFFFF` | `27DBFF00` |

The unchanged CLI-generated ShaderLab also passed the last pixel pair with
its original probe blend state. Thus the game-derived program draws a visible
color under controlled synthetic inputs, and the color responds to the tested
buffer bytes and textures. The byte patch is not a recovered material value:
no field names, game defaults, reference pixels or valid motion vectors are
established. Neither the patch nor the overwrite blend belongs in the exporter.
The CLI now exposes `serialized_common_buffers` for the selected pass and
serialized program stage, separately from the streamed parameter layout. For
1432 the serialized `UnityPerMaterial` is marked with a size of 464 bytes
versus 736 streamed; their field-name lists do not overlap. The serialized
vector indices identify `_TintColorIntensity` at 24, `_TintColorAlpha` at 28,
and `_TintColor` at 64, matching the locations changed by the synthetic tint
experiment. Substituting the saved material values (`1`, `10`, and white)
into those locations in a temporary fragment input still passed the white
texture test with the unmodified exported shader. This corroborates the
candidate mapping but does not validate the other fields or runtime values.
The CLI now supplements the streamed layout when there is one named partial
common layout and its supported float fields fit without duplicate names or
byte overlap. Otherwise it reports why the supplement was skipped. The 1432
export packed all three saved tint values in both stage inputs, reduced
unmapped storage from 240 to 100 bytes per stage, and eliminated all known
static reads into unmapped spans. `_perObjOpacity` remains unresolved.

The unmodified CLI shader with both new buffers produced RT0 `000000FF` and
RT1 `0000FF00` on both white and archived textures with the existing synthetic
geometry and globals. Neither run matched the earlier white-reference test.
With white textures, swapping only the fragment buffer into the original
partial-vertex setup gave `FF0000FF` (clear red) / `0000FF00`; swapping the
merged vertex buffer into the earlier saved-tint-only fragment setup gave
`000000FF` / `27DBFF00`. Both stages therefore change the result independently;
merging the byte layout is not equivalent to restoring the draw.

In Unity 2022.3.62f3 / Built-in / D3D11, temporary RT0 overwrite probes with
both merged buffers, white textures, and synthetic fragment `b1[27].y = 1`
read `FFFFFFFF` for the interpolated vertex color (`v4`) and for the main
texture multiplied by the particle/material tint. Immediately before
`r1.xyzw = r2.xyzw * r1.zzzz`, the probe instead read `F0F0F000` from `r2`.
The alpha therefore reaches zero after the primary texture multiplication
and before that final gate in this fixture. Setting fragment `b1[27].y = 1`
alone did not restore visible RGB on the unmodified shader; neither did the
additional trials varying UV1.z or setting fragment `b2[4].x = 1`.
A follow-up overwrite probe encoded `(base alpha, dissolve alpha, dissolve
selected, alpha before per-draw dither)` in RT0. With white textures the
original test mesh read `FF00FF00`; changing only UV1.z to `0.75` read
`FFFFFFFF`. The unmodified CLI shader with that UV change **and** synthetic
`fragment b2[4].x = 1` (plus the neutral exposure above) passed
`FFFFFFFF` / `0000FF00` with white textures. With the archived textures it
still read `000000FF` / `0000FF00` at the same pixel. These observations
separate two alpha gates in the synthetic test, but do not recover the
original runtime constants.

The archived renderer `3728959819032117727` references the tested material
and mesh `S_plane_501` (246 vertices, 400 triangles). It enables custom
vertex streams `[0,1,3,4,5,34]`, which map to Position, Normal, Color, UV,
UV2 and Custom1XYZW in Unity's 2021.3 `ParticleSystemVertexStream` enum.
The sibling particle system `-8486276653282541089` has a four-component
Custom1 vector with curves for X and Z and constants for Y and W. This is
source evidence for supplying time-dependent custom data. The reusable
`tools/unity_shader_validation/fixtures/ParticleStreamLayout.cs` fixture
confirmed the ordered stream packing by baking a non-instanced test particle
in Unity 2022.3.62f3 / Built-in / D3D11: `TEXCOORD0 = (UV.xy, UV2.xy)`
and `TEXCOORD1 = Custom1XYZW`, both four-component attributes. The probe
asserts the baked layout using distinct known values. This supports sourcing
`TEXCOORD1.z` from the Custom1 Z curve for a stock Unity reproduction; it
is not a capture of Endfield's GPU-instanced draw. A second fixture case
removes UV2 while leaving the requested particle streams unchanged, as on
`S_plane_501`. In the same Unity environment `BakeMesh` returned
`TEXCOORD0 = (UV.xy, UV.xy)` for all fixture vertices and preserved
`TEXCOORD1 = Custom1XYZW`; the fixture now asserts both. Next, bake the
archived mesh with the serialized particle curves at a sampled age and
render with the CLI-exported shader. The diagnostic helper
`tools/prepare_particle_shader_mesh.py` now reverses the project OBJ axis and
winding conversion, packs the measured UV fallback, and samples supported
constant/unweighted Custom1 curves. It does not simulate the prefab, particle
color, or GPU instancing. For `S_plane_501` at normalized age 0.85 it produced
246 vertices, 400 triangles and Custom1 approximately
`(0.242541, 0, 0.839254, 0)`.

With this mesh, the earlier triangle projection left RT1 at the clear pixel.
Changing test vertex `b1[35].z` from 2 to 2.5 brings the near-planar archived
mesh into the synthetic clip volume without changing its winding. In Unity
2022.3.62f3 / Built-in / D3D11 the unchanged CLI probe with merged material
buffers passed `FFFFFFFF` / `0000FF00` using white textures; the four archive
textures produced `000000FF` / `0000FF00` at the same center pixel. The
projection, exposure and per-draw dither are still synthetic. The validation
harness now reads both complete targets and reports the count and inclusive
bounds of pixels that differ from each target's clear color. This measures
observable changes, not geometric coverage: a write equal to the clear
color is indistinguishable from no write. At 32×32, white textures changed
1,000 pixels on each target; the archived textures changed 26 pixels on RT0
and 1,000 on RT1. The archived center pixel matched both black and red
backgrounds in separate runs, so it is not evidence of an opaque black
output. The validation harness now captures linear 32×32 RGBA PNGs with
`--capture-rt0` / `--capture-rt1` and optionally requires a full-image match
with `--reference-rt0` / `--reference-rt1` (maximum error of two 8-bit units
per channel per pixel). Keep the center expectations fixed between runs:
they also determine the clear colors. In the same Unity environment, the
1432 white-texture repeat matched its saved RT0 and RT1 baselines exactly.
Comparing that same draw to the archive-texture RT0 capture failed on 1,000
pixels even though the white draw passed its center-pixel check. These are
harness controls, not an independent game-render reference.

An independent translation reference can execute the exact extracted DXBC
rather than reuse the translated HLSL. The first step is
`tools/d3d11_shader_reference/accept_stages.cpp`. Build it in an x64 MSVC
developer prompt with
`cl /W4 /WX /std:c++17 /EHsc accept_stages.cpp /link d3d11.lib d3dcompiler.lib dxguid.lib`
and pass the CLI's vertex and fragment `.dxbc` files in that order. D3D11
WARP at feature level 11_0 accepted the 7,908-byte VS and 8,356-byte PS
from 1432; swapped stages failed at `CreateVertexShader` (`0x80070057`).
With `--particle-layout`, the tool also checks the reflected vertex signature
and creates the seven-element, 108-byte interleaved input layout for 1432.
This preserves float weights and unsigned integer blend indices as distinct
formats. A valid position-only SM5 vertex shader passed stage creation but
was rejected by the particle layout check.

`--draw-white-fixture <directory>` now runs the exact 1432 DXBC on WARP with
nine supplied constant-buffer files (`vs0.bin`–`vs4.bin`, `ps0.bin`–`ps3.bin`),
a fixed synthetic triangle, and opaque white textures. It writes two top-down
32×32 raw RGBA8 targets (`rt0.rgba`, `rt1.rgba`). Convert them with
`tools/d3d11_shader_reference/rgba_to_png.py --flip-y` to match the observed
vertical orientation of this Unity fixture. The unchanged CLI probe in Unity
2022.3.62f3 / Built-in / D3D11 matched both aligned WARP targets exactly
(maximum channel error 0; 338 changed pixels on each target). The unaligned
comparison differed at 340 pixels per target. The native fixture now uses
the material 510 probe's `Cull Back`, `ZTest LEqual`, `ZWrite Off`, and RT0
`One/OneMinusSrcAlpha` color and alpha blending, with RT1 overwrite. Its
front-face convention accounts for the mirrored projection. With these
states enabled, both regenerated PNGs were byte-for-byte identical to the
previously Unity-matched references. This confirms the opaque fixture still
passes, not that blending and depth are correct for transparent or occluded
draws. `tools/d3d11_shader_reference/pack_geometry.py` packs a Unity
validation mesh into `vertices.bin` and `indices.bin` for the native
`--draw-indexed-white-fixture <directory>` option. The two renderers drew
the archived `S_plane_501` geometry with the age-0.85 Custom1 sample, the
same constant buffers and white textures. After the established vertical
alignment, both 32×32 targets matched exactly (maximum channel error 0;
1,000 changed pixels per target). The native loader also rejected an
out-of-range index before drawing.

The native `--draw-indexed-textured-fixture` mode now accepts five linear
RGBA8 inputs (`t0.bin`–`t4.bin`), prepared from PNGs with
`tools/d3d11_shader_reference/pack_texture.py` (requires Pillow). The test
used archived `_MainTex` and `_SampleTex0`–`_SampleTex2` plus a white
`_InkWashDistortNoiseTex` fixture. With the same mesh, buffers and vertical
alignment, RT1 matched exactly, but RT0 did not: native WARP changed 29
pixels from the clear color versus 26 in Unity, with 24 pixels exceeding
channel tolerance 2 and a maximum error of 52. Reversing the uploaded
texture row order worsened RT0 to 34 pixels over tolerance and a maximum
error of 255. Both tests use synthetic runtime state; the discrepancy is
not yet attributed to a specific cause. The Unity validator's optional
`--audit-textures` reports the SHA-256 of CPU-readable, bottom-first RGBA8
texels plus texture format, mip count, filter and wrap settings. All five
hashes matched the bytes supplied to the native reference, and the Unity
assets reported one mip, Bilinear filtering and Repeat wrapping. Enabling
readability for the audit did not change the 24-pixel RT0 discrepancy or the
exact RT1 match. This rules out differences in the decoded fixture texels,
not differences in GPU resource formats (Unity reports `R8G8B8_UNorm`, native
uses RGBA8), compiled sampler state, raster interpolation, or translation.
The Unity validator now offers `--rgba8-textures` and checks the imported
format. All five inputs reported `R8G8B8A8_UNorm` with unchanged texel hashes;
the WARP comparison still had 24 RT0 pixels over tolerance (max error 52),
with RT1 exact. The native tool's optional final `--hardware` argument also
selected the NVIDIA GeForce RTX 4060 Laptop GPU reported by the Unity editor.
Native hardware and WARP differed on just one RT0 pixel by one channel unit
and matched on RT1. Comparing Unity to that same-adapter DXBC draw still gave
24 RT0 pixels over tolerance (max error 52), with RT1 exact. Neither the
reported RGB/RGBA format nor using WARP explains the observed discrepancy in
this fixture. Isolating each archived texture with the others white gave
141 RT0 pixels over tolerance for `_MainTex`, 4 for `_SampleTex2`, and none
for `_SampleTex0` or `_SampleTex1`. With a temporary shader copy, changing
only the sampler identifiers from Unity texture-associated names to explicit
inline `linear_repeat_sampler` names eliminated all out-of-tolerance pixels.
In the combined archived-texture test RT0 had a maximum error of 1 and RT1
was exact against the original hardware DXBC. `--clear-rt0 000000FF` let the
validator retain the reference's black background while expecting its black
center. On that same test the unmodified CLI output still failed (24 pixels
out of tolerance, max error 52). The test demonstrates parity for the chosen
sampler configuration, not recovery of the game's sampler settings. Next,
use explicit overrides rather than modifying generated files or assuming
that every sampler repeats. The CLI now accepts repeatable
`--shader-probe-linear-repeat <slot>` (fragment slots 0–15) with
`--shader-compile-probe`. It preserves the register, rejects absent slots,
and records applied slots in `explicit_fragment_linear_repeat_slots` in
`.program.json`. The default remains texture-associated sampling. Exporting
1432 again with explicit slots 0–4 reproduced the archived-texture match
without editing the generated ShaderLab: zero out-of-tolerance pixels,
maximum RT0 channel error 1, and exact RT1 in Unity 2022.3.62f3 / Built-in /
D3D11 against the original DXBC WARP reference. This remains a fixture
comparison with synthetic runtime inputs and explicit sampler state, not a
validated reconstruction of a game frame.

The archived `_MainTex` asset for material 510 specifies Bilinear filtering,
Repeat U and Clamp V; the three `_SampleTex` assets specify Bilinear and
Repeat on both axes. The validator now accepts `--texture-wrap PROPERTY=U,V`
to apply per-axis settings. In Unity 2022.3.62f3 / Built-in / D3D11, applying
`--texture-wrap _MainTex=repeat,clamp` to the texture-associated probe changed
its RT0 comparison against the all-repeat reference to 25 pixels beyond
tolerance (maximum channel error 110); RT1 stayed exact. With CLI-generated
inline linear-repeat samplers the same texture import override left the
comparison passing (maximum RT0 error 1; RT1 exact). The Unity texture
settings are therefore evidence about the asset, not proof of the original
shader sampler state. The 1432 D3D11 parameter record also distinguishes the
four named per-material sampler bindings (s1–s4) from the global
`s_linear_repeat_sampler` candidate (s0).

The native textured fixture now accepts an optional `sampler-wraps.txt`
containing exactly ten ASCII digits (no newline): U/V pairs for s0 through
s4, with `0` for Repeat and `1` for Clamp. With `0001000000` (s1 V Clamp
only), the original DXBC and Unity's texture-associated probe each changed
16 RT0 pixels. They still differed at 15 pixels beyond tolerance (maximum
channel error 52); RT1 was exact on the same RTX 4060 Laptop GPU. A malformed
pair was rejected before drawing. Matching the declared per-axis settings
therefore narrows but does not eliminate the RT0 discrepancy in this fixture.
A temporary copy of the CLI shader with only the s1 inline identifier changed
from `linear_repeat_sampler` to `linear_repeatU_clampV_sampler` then matched
both native mixed-axis targets exactly (maximum channel error 0). This
confirms Unity 2022.3.62f3 / Built-in / D3D11 accepts this explicit per-axis
inline spelling. The CLI now emits it with the repeatable
`--shader-probe-linear-repeat-u-clamp-v <slot>` option. A slot cannot be
specified twice, even across override types, and `.program.json` records the
mixed-axis slots separately. A fresh CLI export (`s1` mixed-axis, `s0` and
`s2`–`s4` linear repeat) matched both native mixed-axis images exactly in
Unity 2022.3.62f3 / Built-in / D3D11 without editing the export. Neither
reference establishes how the game binds s1–s4 at runtime, so these options
remain explicit.

The selected-program report now includes `inferred_binding_candidates.TextureSamplerLinks`.
For texture resource rows, bits 16–23 of the first two words appear to identify
an HG descriptor set and bits 0–15 a descriptor index. In the indexed D3D11
VFXBaseV2 sample, all 5,209 kind-0 rows matched a same-name texture descriptor;
all 2,770 non-sentinel sampler words matched a same-name sampler descriptor.
The other 2,439 used `0xffffffff`. For 1432 the report links `_MainTex` and
`_SampleTex0`–`_SampleTex2` to s1–s4, respectively, under the existing stage-slot
hypothesis. `_InkWashDistortNoiseTex` has no named sampler link; this does not
mean t4 is unsampled or disprove the global s0 candidate. The report preserves
both raw words and treats mismatched names/types/indices as unresolved. The
link evidence identifies descriptors, not the source of runtime filter or wrap
settings. The selected-program JSON now retains raw `Samplers` and `Textures`
from the Unity common parameter scope under `serialized_common_buffers`,
including bind points, packed words, and ambiguous name indices. These arrays
are empty in the referenced serialized vertex scopes of D3D11 blobs 1423,
1432, and 1574. Thus this particular metadata source does not account for
their runtime sampler states. The selected-program report now preserves raw
streamed `PackedInfo` for each descriptor candidate and labels only exact
observed sampler patterns. Across 1,422 D3D11 VFXBaseV2 parameter records,
all 13 distinct PerMaterial sampler names used `0x0001ffff`; the ten Global
names each had a stable word (for example, linear Repeat `0x00010001`, linear
Clamp `0x00010055`). The refreshed 1432 report classifies s0 as a named global
pattern and s1–s4 as per-material sentinels. This does not decode arbitrary
bit fields or establish how the runtime populates per-material sampler state.
The generator does not consume these labels. Explicit linear sampler overrides
now also require exactly one default-mode sampler declaration in the original
SM5.0 fragment bytecode, before decompilation. The CLI rejected comparison
sampler s2 in 1423 and accepted ordinary s2 in 1432. This guard does not infer
filtering or wrapping. Next, validate the source of that state against
reference runtime evidence before automating selection. A matched-input bytecode reference tests translation
fidelity, not equivalence to an actual game frame.
No instrumentation or synthetic values enter the exporter. Keep the corrected
projection confined to the diagnostic fixture; the export must not bake it in.
This check is not a substitute
for a representative mesh, material, and reference image for a game shader. The verification fixture
passed and the VFXBaseV2 experimental reconstruction failed as expected on this
machine with Unity 2022.3.62f3 / D3D11.

### Native decompiler trial (VFXBaseV2, D3D11 blob 1422)

The repository's existing Windows x64 `HLSLDecompiler.dll` (used by
`AnimeStudio.Utility/ShaderConverter.cs`) produced HLSL for both stages of the
selected record. A temporary ShaderLab wrapper used `SHADER_STAGE_VERTEX` and
`SHADER_STAGE_FRAGMENT` to keep the two stages' register declarations separate.
Unity 2022.3.62f3 Built-in / D3D11 initially rejected the generated sampler
names `s0_s` and `s1_s`. In this fragment, `s0_s` is used only with `t1`, and
`s1_s` only with `t0`. Renaming them to `samplert1` and `samplert0` without
changing their explicit registers passed the compile smoke test. Unity still
warned about a partially initialized vertex output (`o4`) and mixed signed and
unsigned arithmetic. This did not verify sampler state, binding names, runtime
inputs or rendering. Do not apply this naming rule to shared samplers without
checking whether doing so would change the original sampler state.

### Reproducible CLI compile probe

On Windows x64, build the CLI with `-p:EnableShaderCompileProbe=true` to stage
the existing native decoder for local experiments (not for publishing). Add
`--shader-compile-probe` to the `original --shader-program` command above;
for the material candidate described above, use `0:1432`. The CLI itself then
writes a `.compile-probe.shader` and records it as `diagnostic_unvalidated` in
`.program.json`. Optionally add `--shader-probe-material <vfx-material.json>`
using the Material metadata path from `vfx-report.json`. The CLI checks the
shader file and exact path ID, requires one referenced pass and one matching
state row, and rejects programs missing any valid material keyword. Extra
program keywords are allowed; this does not select or verify a runtime variant.
The probe records the material identity and emits the supported scalar state
subset. It also exposes an inferred fragment texture as a ShaderLab `2D`
property when its DXBC declaration has one descriptor candidate and that name
matches one serialized 2D property with a recognized default. The HLSL texture
and associated sampler are renamed together while their explicit register
numbers remain unchanged. `.program.json` lists these as
`compile_probe.inferred_texture_properties`. For blob 1432 this exposes
`_MainTex`, `_SampleTex0`–`_SampleTex2`, and `_InkWashDistortNoiseTex`.
This does not assign textures from the material archive or restore sampler
state. `compile_probe.constant_buffer_slots` lists stage-qualified cbuffer names,
registers, and exact DXBC row counts. The probe checks that the native HLSL
matches those counts before renaming both the buffer and its array, leaving
registers and accesses intact. For example, blob 1432 uses separate names
`EndfieldProbe_vertex_b0` (2 rows) and `EndfieldProbe_fragment_b0` (28 rows),
which can be supplied independently via `--constant-buffer`. The CLI-generated
probe passed compilation with these names; game buffer bytes and rendering were
not validated. Run `tools/validate_unity_shader.py` on the emitted file separately.

With a material sidecar, a unique inferred `UnityPerMaterial` slot and a
recognized scalar/vector layout, the CLI also writes diagnostic
`.probe-buffer.bin` inputs from saved floats, colors/vectors and texture
scale/offset values. `compile_probe.partial_material_buffer_inputs` identifies
the stage slot and records which fields were supplied, outside the stage
extent, or unresolved and zero-filled. This does not recover shader defaults,
per-draw values, camera globals, or padding contents. In blob 1432 with
`M_fx_jsspsi_attack_tt_510`, the vertex input is 720 bytes (68 supplied fields)
and the fragment input is 736 bytes (69 supplied fields). Both lack
`_perObjOpacity`; it remains explicitly unresolved. These are test inputs,
not captured game buffer bytes.
The CLI-generated 1432 probe with `M_fx_jsspsi_attack_tt_510` passed Unity
2022.3.62f3 / Built-in / D3D11 compilation. Pairing the same material with 1574
was rejected before emission because required keywords were absent. Neither
case establishes runtime resource bindings or visual equivalence.

The diagnostic wrapper lives in `HgShaderLabProbe.cs`. It preserves explicit
registers and rejects unsupported sampler uses. Without an override, an
ordinary sampler must still have exactly one associated texture. With an
explicit override, multiple textures may share the same register, provided
every use is a recognized sample on a uniquely declared texture. Regression
tests cover both paths and reject untracked uses and comparison declarations. Invoked against the
same real stage texts, the project wrapper also passed the Unity compile smoke
test. It is not a render-tested reconstruction.

Two more VFXBaseV2 records passed the same Unity compile check: 1424
(`HG_ENABLE_MV`, `_USE_BRIGHT`) and 1425 (`HG_ENABLE_MV`, `_SAMPLE_TEX0`).
Record 1423 (`HG_ENABLE_MV`, `_USE_LIGHTING`) initially failed because its
fragment stage shares `s0_s` across `t5`, `t7`, `t8` and `t6`. With an explicit
linear-repeat override on s0, the shared uses pass the wrapper check, but
1423 still fails before emission because its comparison sampler declaration
is unsupported. No comparison sampler substitution or fallback was applied.

The reusable `tools/unity_shader_validation/fixtures/ComparisonSampler.shader`
and `ComparisonSamplerCheck.cs` establish a separate Unity control. In a
scratch Unity 2022.3.62f3 / Built-in / D3D11 project, run
`-executeMethod ComparisonSamplerCheck.Run -force-d3d11`. A `Shadowmap`
render texture configured for `CompareDepths` and cleared to 0.5 yielded
`00FF00FF` for `SampleCmpLevelZero` references 0.25 and 0.75, respectively
(encoded as the R and G channels). A separate RGBA8 PNG test with red 128
returned `808000FF`: the compiled shader did not perform a meaningful depth
comparison with that ordinary texture input. This proves comparison behavior
for the shadow-texture fixture, not the original game's comparison function,
filter or shadow resource binding. The independent native control
`tools/d3d11_shader_reference/check_comparison.cpp` (x64 MSVC:
`cl /W4 /WX /std:c++17 /EHsc check_comparison.cpp /link d3d11.lib d3dcompiler.lib`)
uses a depth SRV cleared to 0.5 and a clamp comparison sampler. D3D11 WARP
11_0 returned R/G `00FF` with GreaterEqual and `FF00` with LessEqual.
The original uniform-depth fixture could not distinguish Greater from
GreaterEqual. In the extended fixture, the left and right halves contain
exact depths 0 and 1 (checked via `Load` and equality in the Unity shader).
Two samples at the boundary test linear comparison filtering, and two more
compare equal values at texel centers. Native WARP returned `80800000` for
Greater and `8080FFFF` for GreaterEqual. Unity 2022.3.62f3 / Built-in / D3D11
returned `7F7F0000`: the equality samples both fail, matching strict Greater,
and the filtered channels match within one RGBA8 unit. The fixture also
samples the split depth at U = -0.125 and 1.125 (V = 0.5, reference = 0.5).
Native WARP returned `FF0000FF` with Clamp U and `00FF00FF` with Repeat U;
Unity returned `FF0000FF`, exactly matching Clamp U. This tests U addressing
only; it does not establish V addressing or the game's sampler settings.
The diagnostic CLI now accepts `--shader-probe-linear-clamp-compare <slot>`.
It requires SM5.0 comparison-mode declaration evidence and decoded HLSL
with a matching comparison sampler used only by `SampleCmpLevelZero` on one
explicitly registered 2D resource. For LOD 600 blob 1423, options
`--shader-probe-linear-repeat 0 --shader-probe-linear-clamp-compare 2` produced
a diagnostic shader that passed forced compilation in Unity 2022.3.62f3 /
Built-in / D3D11. This is not draw validation: `t4` has a single inferred
candidate, `_ASMShadowmapTex`, but the runtime-created depth view and content
are not known. The initial compile used Repeat on shared `s0` as a diagnostic
substitute. The CLI now also accepts `--shader-probe-linear-clamp <slot>` for
ordinary samplers. A fresh export with `--shader-probe-linear-clamp 0
--shader-probe-linear-repeat 1 --shader-probe-linear-clamp-compare 2` passed
forced compilation in the same Unity environment. This matches the three
named sampler candidates (`s_linear_clamp_sampler`, `s_linear_repeat_sampler`,
`s_linear_clamp_compare_sampler`) as explicit choices, not automatic runtime
state recovery. The shared `s0` keeps its register and all four texture uses;
`.program.json` reports its override in `explicit_fragment_linear_clamp_slots`.
The stage inventory now reports `ComparisonSamples` directly from DXBC,
separate from names inferred from serialized descriptors. A fresh 1423
extraction found four fragment `sample_c_lz` instructions at program word
offsets 2177, 2190, 2229, and 2251, all using `t4`/`s2`, and none in the
vertex stage. Unsupported operand shapes retain the opcode and offset with
unresolved slots. This confirms the pairing in the original bytecode, not
which runtime texture view or sampler state was bound. Before emitting an
opt-in comparison probe, the CLI now checks that every inventoried comparison
instruction is a resolved `sample_c_lz` for an opted-in slot and a DXBC-declared
2D texture. It compares the static `(texture slot, sampler slot)` pairs and
occurrence counts against the decoded `SampleCmpLevelZero` calls. Regression
cases reject missing, extra, or mismatched calls and unresolved bytecode
operands. A fresh 1423 CLI export passed this check and forced compilation in
Unity 2022.3.62f3 / Built-in / D3D11. The check does not validate coordinates,
control flow, or actual depth bindings. Next, recover the shadow and lighting
inputs for a matched draw.

Next, verify native decoder provenance and instruction coverage, and recover
sampler state and runtime bindings before adding an export path. The
alternative ShaderRipper library could not restore when simply retargeted to
.NET 9 (`AssetRipper.Tpk` 2.0.0 and `AssetRipper.IO.Endian` 2.1.0 require .NET 10).
