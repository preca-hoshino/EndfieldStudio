# Character models and animation

The `model` command exports standard binary FBX files through the existing
AnimeStudio model converter and FBX backend. It includes the transform hierarchy,
skin weights and bind poses, mesh attributes, material assignments, blendshapes,
decoded animation keyframes, and PNG textures. It requires Windows x64 for the
bundled native FBX library.

Select resources by their original asset paths rather than hashed bundle names.
The selection follows the manifest's direct bundle dependencies transitively.
`selection.json` records the matching paths, complete source selection, physical
VFS layers, and missing dependencies. Missing dependencies fail the command.

For the two audited character recipes, the [PowerShell workflow](../tools/export_characters.ps1)
exports the playable models with separate motions, followed by related forms,
NPC models, weapons and ability attachments. It requires empty destinations and
stops on an unsuccessful command or completion report:

```powershell
pwsh -File tools/export_characters.ps1 -Character Both
pwsh -File tools/export_characters.ps1 -Character Si -Parts Related -SkipBuild
```

The default game installation is `D:/Hypergryph Launcher/games/Endfield Game`;
override it with `-GamePath`. Output defaults to the ignored
`ExtractedAssets/Characters/祀` and `ExtractedAssets/Characters/庄方宜` directories.
Use `-OutputRoot` for a fresh extraction and `-Parts Main` or `Related` for an
individual stage. Unity particle simulation and gameplay scripts require engine
logic; the related-model pass retains their renderable geometry where present.

```powershell
dotnet --roll-forward Major AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll model `
  --vfs '<game>/Endfield_Data/Persistent' `
  --base-vfs '<game>/Endfield_Data/StreamingAssets' `
  --out './ExtractedAssets/Characters/Si' `
  --asset-path jsspsi --root-name '^chr_0036_jsspsi_postmodel$' `
  --model-path '/characters/chr_0036_jsspsi_postmodel\.prefab$' `
  --animation-name '^(?:a_actor_(?:jsspsi|girl)_|(?:dlgtl_|a_facialmorph_).*_chr_0036_jsspsi(?:_|$))' `
  --split-animations
```

Use `--list` first to write the selection without loading Unity objects or
exporting FBX. Use a new output directory when changing the selection. A run
replaces reports but does not remove files from previous runs.
`--max-memory-gb` sets parser allocation guards, including cumulative object
reading and individual files. It measures allocations rather than resident
process memory. Split animation export keeps only one clip's decoded keyframes
at a time.

When an update layer is present, its manifest and file index are authoritative.
Unchanged physical chunks may remain in the base installation. The overlay
resolver looks up the exact chunk across both layers while retaining the current
offsets and encryption parameters. It permits an older index entry only when a
nonzero content hash and the file length both match. A missing or truncated
current asset cannot silently become a stale same-named asset.

`--root-name` filters the names of model hierarchy roots after the resource
selection is loaded. It does not filter source assets or clip names. Different
prefabs can share a root name; use `--model-path` to restrict roots to the original
prefab bundles. Matching model bundles and their dependencies are added to the
resource selection. `--animation-name` independently selects clip names, while
reports retain the identities and reasons for skipped clips. Without source
scoping, duplicate root names receive numeric output suffixes and retain their
serialized identities in the reports. `--no-animations` exports
related geometry and textures without converting the selected clips.

For multiple independent rigs, `--animation-rules <json>` accepts an array of
`RootPattern` / `AnimationPattern` regular-expression pairs. A clip is applied to
a root only when both patterns in the same rule match. Roots with no rule remain
in bind pose, and a matched root whose owned clips were not loaded is an error.
This preserves summon, attachment and alternate-form motions on their actual
skeletons. The character workflow uses the explicit rules in
[character_related_animations.json](../tools/character_related_animations.json).
Rules select loaded clips; include their original source paths in `--asset-path`
when a library is outside the character's own filename group.

## Output

Each model has a separate directory containing:

- `model.fbx`: the complete hierarchy, geometry, skin and morph targets.
- PNG textures beside the FBX, so its relative texture references work when the
  entire directory is moved together.
- `materials.json`: every source texture slot, its decoded filename, UV scale
  and offset, shader identity, and material parameters. This retains custom ramps,
  masks, face maps and other slots outside standard FBX material channels.
- `renderers.json`: source activation, renderer visibility, mesh/material
  identities, original mesh pointer IDs, and explicitly labeled name-based LOD
  annotations.
- `skeletal-morph.json`, when available: decoded virtual facial control names,
  source configuration identity, bone base poses and additive pose deltas.
- `model-report.json`: geometry, skin, texture, morph and animation counts,
  unresolved references, and errors.

With `--split-animations`, the main model is in bind pose and each decoded clip is
written to `animations/*.fbx`. Animation conversion reuses the model's skeleton
and morph maps, exports one clip at a time, and releases its keyframes before the
next clip. Clips with morph curves also include the geometry needed by those
curves. Import the complete model first, then apply a motion to the same rig.
Without this option, the main FBX contains its matching animation takes.

FBX coordinates are Unity meters (`UnitScaleFactor=100`, centimeters per source
unit). For older exports, `tools/set_fbx_units.py` patches only the two unit
metadata doubles without changing geometry, skinning or animation. Normalize
both models and their motions together, not just one side of an import.

Clips containing typed Camera bindings also produce
`animations/cameras/*.camera.json`. Each animation report links its
`CameraAnimationFile` and decoded scalar sample count separately from bone
keyframes. These sidecars preserve local position, quaternion XYZW, vertical
field of view in degrees, unknown typed properties, and the original standard
streamed cubic/dense/constant storage. No runtime anchors or parent transforms
are invented. Create a directly editable camera scene using Blender:

```powershell
& '<Blender>\blender.exe' --background --factory-startup --python-exit-code 2 `
  --python tools\prepare_camera_blend.py -- `
  --camera-dir '<model directory>\animations\cameras' `
  --out '<character directory>\cameras.blend' `
  --report '<character directory>\camera-verification.json' `
  --fbx-dir '<character directory>\CameraFBX' --expect-motion
```

The tool saves and reopens the camera scene before verifying sampled transforms
and animated vertical FOV. With `--fbx-dir`, it also exports one camera FBX per
clip and reimports it to verify world position, optical rotation and vertical
FOV at matching source sample times (1 mm, quaternion dot error 1e-5 and
0.001 degree tolerances). Camera motion is local source motion, not a complete
reconstruction of the game's camera director.
When scanning a directory, camera FBX output preserves its relative subfolders
so equal clip names exported for multiple related model roots do not overwrite
one another.

For clips with unmatched tracks, animation reports list every
`UnresolvedTransformBindings` source hash,
attribute and available path separately; missing paths no longer collapse into
one null track. Non-camera missing transforms are additionally preserved in
`animations/unresolved-transforms/*.fbx` (`UnresolvedTransformFile`). This is a
virtual editing rig, not recovered parenting or a claim that those curves target
the selected character. The original hash remains in its `unknown <hash>` node
name when no source path is available. Such motion must not be rebound to the
main skeleton by name guesses. Si's `ult_long01` and `ult_long02` motions instead
belong to their dedicated dragon rigs and are excluded from the main recipe.
`prepare_character_blend.py` keeps those unresolved rigs hidden and separate,
just like supplemental facial control rigs. `audit_model_exports.py` checks
their references and camera documents, and rejects split motions without an
exported asset instead of accepting zero-keyframe entries silently.
The audit also requires supplemental assets when facial Y/Z or unmatched
keyframes are reported, checks camera roundtrip reports when present, and
includes Markdown delivery instructions in the optional SHA-256 manifest.

Native model FBX uses meter-valued coordinates with unit scale 100. Camera FBX
written by Blender instead uses centimeter-valued coordinates with unit scale 1;
its world-space meter positions are verified by reimporting the file. Do not
apply the legacy unit-metadata patch to these Blender-generated camera files.

The command writes `load-report.json` before model conversion. Required model
objects that failed to parse make the run fail. It distinguishes unavailable
geometry/material/bone references from game components such as colliders and
LODGroup, which remain informational. Nonzero exit codes and report errors must
be addressed before considering an export complete.
Custom AnimatorController and AnimatorOverrideController objects retain their
metadata identity without deserializing the game's engine state machines.
Explicit AnimationClips are decoded independently of those controllers.

All source LODs and shadow proxy meshes are retained. An FBX importer may show
them simultaneously; select LOD0 for normal viewing and hide other LODs and shadow
proxies. Their names and visibility metadata remain available for automation.
Standard FBX materials provide a starting point for rendering; reproducing the
game's custom shaders requires the supplemental textures and material parameters.

Some source prefabs contain renderers whose serialized mesh pointers are all
null because gameplay supplies their geometry at runtime. The exporter preserves
their hierarchy, materials and decoded textures, marks `GeometrySource` as
`runtime_populated`, and records the exact null pointer IDs. This classification
does not represent a recovered mesh; missing non-null mesh references still fail.

## ACL animation

Endfield ACL transform and scalar buffers are decoded with the pinned native
[ACL wrapper](../AnimeStudio.ACLNative/README.md). The binding adapter restores
the position, rotation and scale mask planes, constants, defaults, and supported
blendshape curves. It validates compressed payload hashes and rejects invalid
dimensions instead of emitting empty animation takes.

Root displacement already present in skeletal tracks is exported once. The
separate humanoid root buffer is decoded and validated as auxiliary engine data;
it is not added a second time to the skeleton. Animator procedural parameters and
gameplay scripts are separate from ordinary FBX bone and morph animation. Each
animation report lists source binding classes and unsupported scalar bindings;
a clip with no matching bone or morph keyframes is retained in the report and
does not create an empty FBX. Constant-key clips remain usable static poses.

**Humanoid body-motion limitation:** decoded Animator scalar bindings are not
converted into Humanoid muscle animation or baked onto FBX bones by the model
exporter. Consequently a clip can contain valid accessory or finger tracks
while its principal body motion is missing. The `UnsupportedScalarBindings` and
`SourceBindingClasses` report fields identify omitted bindings, but include
non-muscle parameters too; do not assign them to bones by name or index alone.
Recovering body motion requires the matching authored Avatar, evaluation of the
Humanoid channels, and a deliberate root-motion policy outside this FBX path.
Successful export and resolved paths for existing tracks do not establish full
source animation coverage.

Virtual skeletal facial clips require the matching authored face configuration.
The managed-reference TypeTree reader decodes that configuration with bounds and
schema checks. Control path hashes are resolved exactly, and their streamed
cubic weights are sampled at the original clip rate before applying the authored
bone translation, rotation and scale deltas to the target bind pose. Per-clip
`SkeletalMorphBake` reports retain mapped controls, sampling and active unknown
controls. An active unsupported control is an export error; a zero-valued unknown
control is reported without inventing a bone mapping.

Nonzero control Y/Z channels are reported in `NonWeightControlChannels` and
preserved with their XYZ samples on an independent editable
`animations/source-controls/*.fbx` rig, referenced by `SourceControlFile`.
Only the authored X weight drives configured facial bones; Y/Z are not assigned
an unproven facial meaning. The Blender preparation tool keeps that supplemental
rig and its actions separate from the main character skeleton.

## Verification

Run the executable regression suite after a Release build:

```powershell
dotnet build AnimeStudio.Endfield.Tests/AnimeStudio.Endfield.Tests.csproj -c Release
dotnet --roll-forward Major AnimeStudio.Endfield.Tests/bin/Release/net9.0/AnimeStudio.Endfield.Tests.dll
```

The ACL fixture is original synthetic motion, with no game data checked in.
Regression tests cover dependency graphs, layered VFS resolution, missing assets,
original-path selection, ACL samples, masks, constants, defaults and corruption.

Use the [Blender verifier](../tools/validate_character_fbx.py) for real format and
deformation checks:

```powershell
& '<Blender>/blender.exe' --background --factory-startup `
  --python tools/validate_character_fbx.py -- `
  --fbx './ExtractedAssets/Characters/Si/chr_0036_jsspsi_postmodel/model.fbx' `
  --animation-fbx './ExtractedAssets/Characters/Si/chr_0036_jsspsi_postmodel/animations/A_actor_jsspsi_battle_attack_01.fbx' `
  --out './ExtractedAssets/Characters/Si/blender-verification.json' `
  --expect-skinned --expect-motion --expect-deformation
```

The verifier imports the actual FBX, decodes all referenced images, compares
geometry counts, and applies the separate motion to the model's original rig.
Its report records the sampled frames, moving bones and deformed vertices, so the
scope of runtime validation is explicit. Passing one motion does not imply that
all other exported clips were imported into Blender.

The [Blender preparation tool](../tools/prepare_character_blend.py) saves a
convenient `.blend` scene with all geometry retained, alternate LODs grouped and
hidden, relative external textures, and selected motions applied to the original
rig. Renderer metadata supplies source visibility; LOD selection is explicitly
recorded as an inference from object names. Custom material slots and parameters
are also preserved in Blender Text blocks for shader reconstruction.

```powershell
& '<Blender>/blender.exe' --background --factory-startup --python-exit-code 2 `
  --python tools/prepare_character_blend.py -- `
  --fbx '<model directory>/model.fbx' --out '<model directory>/character.blend' `
  --animation-fbx '<model directory>/animations/<selected motion>.fbx'

& '<Blender>/blender.exe' --background --factory-startup `
  --python-exit-code 2 --python tools/validate_prepared_blend.py -- `
  --blend '<model directory>/character.blend' --decode-images `
  --out '<character directory>/prepared-verification.json'
```

The Blender morph regression creates original triangle meshes and real FBX
files to verify that equal shape names on different meshes stay isolated:

```powershell
& '<Blender>/blender.exe' --background --factory-startup --python-exit-code 2 `
  --python tools/test_prepare_character_blend.py
```

The repository ignores `ExtractedAssets/` in its entirety. Keep game content,
temporary bundles, local catalogs, Blender files and verification reports there;
commit only reusable code, original tests and documentation.

Audit a completed output tree and optionally write streaming SHA-256 checksums:

```powershell
python tools/audit_model_exports.py --root ExtractedAssets/Characters `
  --out ExtractedAssets/Characters/audit.json --hashes
```

The audit checks completion reports, every referenced binary FBX header and all
PNG chunk CRCs. It lists clips with no FBX and their source binding classes.
This format/integrity audit complements the actual Blender import and deformation
checks above.
