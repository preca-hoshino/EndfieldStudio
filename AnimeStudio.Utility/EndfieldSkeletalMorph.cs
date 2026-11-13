using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AnimeStudio
{
    /// <summary>The authored skeletal face controls and their additive per-bone TRS poses.</summary>
    public sealed class EndfieldSkeletalMorphConfig
    {
        public string Name { get; private set; }
        public string SourceFile { get; private set; }
        public long SourcePathId { get; private set; }
        public string AvatarName { get; private set; }
        /// <summary>Complete decoded authoring fields, including shader defaults and managed reference payloads.</summary>
        public IDictionary SourceData { get; private set; }
        [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public IImported LastSourceControlModel { get; private set; }
        public List<EndfieldSkeletalMorphBone> BasePose { get; } = new();
        public List<EndfieldSkeletalMorphControl> Controls { get; } = new();
        private readonly Dictionary<uint, EndfieldSkeletalMorphControl> byPath = new();
        private readonly Dictionary<int, string> bonePaths = new();
        private readonly Dictionary<int, EndfieldSkeletalMorphBone> targetPose = new();
        private readonly Dictionary<int, System.Numerics.Quaternion> rotationOffsets = new();
        public List<EndfieldSkeletalMorphReferenceDifference> ReferenceDifferences { get; } = new();

        public static EndfieldSkeletalMorphConfig Discover(AssetsManager manager, Avatar target, ImportedFrame root)
        {
            if (manager == null || target == null) return null;
            var matches = new List<EndfieldSkeletalMorphConfig>();
            foreach (var source in manager.assetsFileList.SelectMany(file => file.Objects).OfType<MonoBehaviour>())
            {
                if (!source.m_Name.StartsWith("data_facemorph_avatar_", StringComparison.Ordinal)) continue;
                var tree = ManagedReferenceTypeTreeReader.Read(source);
                var pointer = Object(tree["avatar"]);
                var avatarPointer = new PPtr<Avatar>(Int(pointer["m_FileID"]), Convert.ToInt64(pointer["m_PathID"]), source.assetsFile);
                if (!avatarPointer.TryGet(out var sourceAvatar) || !EquivalentAvatar(sourceAvatar, target)) continue;
                var config = FromTypeTree(tree);
                config.SourceFile = source.assetsFile.fileName;
                config.SourcePathId = source.m_PathID;
                config.AvatarName = sourceAvatar.m_Name;
                config.Bind(root);
                matches.Add(config);
            }
            if (matches.Count > 1) throw new InvalidDataException("Multiple skeletal morph configurations match avatar " + target.m_Name);
            return matches.SingleOrDefault();
        }

        private static bool EquivalentAvatar(Avatar source, Avatar target) => ReferenceEquals(source, target) ||
            (source.m_Name.Replace("_genericAvatar", "Avatar", StringComparison.Ordinal) ==
                target.m_Name.Replace("_genericAvatar", "Avatar", StringComparison.Ordinal) &&
                source.m_TOS.Count == target.m_TOS.Count && source.m_TOS.All(pair =>
                    target.m_TOS.TryGetValue(pair.Key, out var path) && pair.Value == path));

        public static EndfieldSkeletalMorphConfig FromTypeTree(IDictionary tree)
        {
            var result = new EndfieldSkeletalMorphConfig { Name = Convert.ToString(tree["m_Name"]), SourceData = tree };
            var data = Object(tree["data"]);
            var names = Array(data["allBoneNames"]).Select(Convert.ToString).ToArray();
            var poses = Array(data["basePoseConfig"]).Select(value => ReadBone(Object(value))).ToArray();
            if (names.Length != poses.Length) throw new InvalidDataException("Skeletal morph bone names and base poses differ in length");
            var ids = new HashSet<int>();
            for (var index = 0; index < poses.Length; index++)
            {
                var bone = poses[index];
                bone.Name = names[index];
                if (Hash(bone.Name) != bone.NameHash || !ids.Add(bone.Id))
                    throw new InvalidDataException("Skeletal morph base bone name/hash or ID is inconsistent");
                result.BasePose.Add(bone);
            }
            var references = Array(Object(tree["references"])["RefIds"]).Select(Object)
                .ToDictionary(value => Convert.ToInt64(value["rid"]), value => Object(value["data"]));
            var mappingNames = Array(data["morphMappingNames"]).Select(Convert.ToString).ToArray();
            var mappings = Array(data["morphMappingCfgs"]).Select(Object).ToArray();
            if (mappingNames.Length != mappings.Length) throw new InvalidDataException("Skeletal morph names and mapping arrays differ in length");
            for (var index = 0; index < mappings.Length; index++)
            {
                if (!references.TryGetValue(Convert.ToInt64(mappings[index]["rid"]), out var value))
                    throw new InvalidDataException("Skeletal morph mapping references an absent managed object");
                var control = new EndfieldSkeletalMorphControl
                {
                    Name = mappingNames[index], Id = Int(value["id"]), NameHash = UInt(value["nameHash"]),
                    TagHash = UInt(value["tagHash"]), PartType = Int(value["partType"]),
                    Bones = Array(value["bones"]).Select(item => ReadBone(Object(item))).ToList(),
                };
                if (Hash(control.Name) != control.NameHash) throw new InvalidDataException("Skeletal morph control name/hash mismatch");
                foreach (var delta in control.Bones)
                {
                    var basis = poses.SingleOrDefault(bone => bone.Id == delta.Id);
                    if (basis == null || basis.NameHash != delta.NameHash)
                        throw new InvalidDataException("Skeletal morph delta references a missing or inconsistent base bone");
                    delta.Name = basis.Name;
                }
                string group = control.PartType switch
                {
                    1 => "r_eye_ctrls", 2 => "l_eye_ctrls", 4 => "r_brow_ctrls", 8 => "l_brow_ctrls", 16 => "mouth_ctrls", _ => null,
                };
                if (group != null)
                {
                    control.Path = group + "/" + control.Name;
                    control.PathHash = Hash(control.Path);
                    if (!result.byPath.TryAdd(control.PathHash.Value, control)) throw new InvalidDataException("Duplicate skeletal morph control path");
                }
                else
                {
                    control.ShaderVectorIndex = value.Contains("vectorIndex") ? Int(value["vectorIndex"]) : null;
                    control.ShaderParameterReference = value.Contains("shaderParam") ? Convert.ToInt64(Object(value["shaderParam"])["rid"]) : null;
                }
                result.Controls.Add(control);
            }
            return result;
        }

        /// <summary>Requires a unique exact leaf name for every configured bone; ambiguous rigs are rejected.</summary>
        public void Bind(ImportedFrame root)
        {
            bonePaths.Clear();
            targetPose.Clear();
            rotationOffsets.Clear();
            ReferenceDifferences.Clear();
            foreach (var bone in BasePose)
            {
                var matches = root.FindChilds(bone.Name).ToArray();
                if (matches.Length != 1) throw new InvalidDataException($"Skeletal morph bone '{bone.Name}' has {matches.Length} target matches");
                bonePaths.Add(bone.Id, matches[0].Path);
                var frame = matches[0];
                var position = new Vector3(-frame.LocalPosition.X, frame.LocalPosition.Y, frame.LocalPosition.Z);
                targetPose.Add(bone.Id, new EndfieldSkeletalMorphBone { Id = bone.Id, Position = position, Scale = frame.LocalScale });
                var sourceRotation = Fbx.EulerToQuaternion(bone.Rotation);
                var actualRotation = frame.LocalRotation;
                rotationOffsets.Add(bone.Id, Numerics(actualRotation) * System.Numerics.Quaternion.Inverse(Numerics(sourceRotation)));
                float positionDifference = (position - bone.Position).Length();
                float rotationDifference = Math.Max(0, 1 - Math.Abs(Quaternion.Dot(actualRotation, sourceRotation)));
                float scaleDifference = (frame.LocalScale - bone.Scale).Length();
                if (positionDifference > 0.0001f || rotationDifference > 0.00001f || scaleDifference > 0.0001f)
                    ReferenceDifferences.Add(new() { Bone = bone.Name, PositionDifference = positionDifference,
                        RotationDotDifference = rotationDifference, ScaleDifference = scaleDifference });
            }
        }

        /// <summary>Decodes virtual face-control position-X curves and samples original cubic segments onto bone poses.</summary>
        public bool InspectSource(AnimationClip clip, out EndfieldSkeletalMorphBakeReport report) => TryBake(clip, null, out report);

        /// <summary>A null animation audits source curves without allocating bone keyframes.</summary>
        public bool TryBake(AnimationClip clip, ImportedKeyframedAnimation animation, out EndfieldSkeletalMorphBakeReport report)
        {
            report = null;
            LastSourceControlModel = null;
            var bindings = clip.m_ClipBindingConstant?.genericBindings;
            if (bindings == null || bindings.Count == 0 || !bindings.Any(binding => byPath.ContainsKey(binding.path))) return false;
            if (bindings.Any(binding => binding.typeID != ClassIDType.Transform || binding.attribute != 1) || EndfieldAclDecoder.HasData(clip))
                throw new NotSupportedException("Mixed or ACL-compressed virtual skeletal morph bindings require a dedicated source evaluator");
            if (bonePaths.Count != BasePose.Count) throw new InvalidOperationException("Skeletal morph configuration must be bound before baking");
            var source = new UnityAnimationScalarSampler(clip, checked(bindings.Count * 3));
            float rate = clip.m_SampleRate;
            float duration = clip.m_MuscleClip.m_StopTime;
            if (!float.IsFinite(rate) || rate <= 0 || !float.IsFinite(duration) || duration < 0)
                throw new InvalidDataException("Invalid skeletal morph animation sampling grid");
            int frames = checked((int)Math.Ceiling(duration * (double)rate - 0.0001) + 1);
            if (frames > 1_000_000) throw new InvalidDataException("Skeletal morph animation exceeds one million samples");
            var mapped = bindings.Select((binding, index) => (binding, index, control: byPath.GetValueOrDefault(binding.path))).ToArray();
            report = new EndfieldSkeletalMorphBakeReport
            {
                Configuration = Name, ConfigurationFile = SourceFile, ConfigurationPathId = SourcePathId,
                SourceControlBindings = bindings.Count, MappedControlBindings = mapped.Count(item => item.control != null),
                UnmappedControlBindings = mapped.Count(item => item.control == null), SampleCount = frames,
                BoneCount = BasePose.Count, SampleRate = rate, Duration = duration,
                ReferenceDifferences = ReferenceDifferences,
                ShaderOnlyConfigurationControls = Controls.Where(control => control.Path == null).Select(control => control.Name).ToList(),
            };
            var active = new HashSet<uint>();
            var unknown = new Dictionary<uint, float>();
            var nonWeight = new Dictionary<uint, EndfieldNonWeightSkeletalMorphControl>();
            var tracks = animation == null ? null : BasePose.ToDictionary(bone => bone.Id, bone => animation.FindTrack(bonePaths[bone.Id]));
            for (int frame = 0; frame < frames; frame++)
            {
                float time = Math.Min(duration, frame / rate);
                var positions = animation == null ? null : targetPose.ToDictionary(pair => pair.Key, pair => pair.Value.Position);
                var rotations = animation == null ? null : BasePose.ToDictionary(bone => bone.Id, bone => bone.Rotation);
                var scales = animation == null ? null : targetPose.ToDictionary(pair => pair.Key, pair => pair.Value.Scale);
                foreach (var item in mapped)
                {
                    int offset = item.index * 3;
                    float weight = source.Value(offset, time);
                    float y = source.Value(offset + 1, time), z = source.Value(offset + 2, time);
                    if (!float.IsFinite(weight) || !float.IsFinite(y) || !float.IsFinite(z))
                        throw new InvalidDataException("Skeletal morph control has a non-finite value");
                    if (Math.Abs(y) > 1e-6f || Math.Abs(z) > 1e-6f)
                    {
                        if (!nonWeight.TryGetValue(item.binding.path, out var channels))
                        {
                            channels = new() { PathHash = item.binding.path, Path = item.control?.Path };
                            nonWeight.Add(item.binding.path, channels);
                        }
                        channels.MaximumAbsoluteY = Math.Max(channels.MaximumAbsoluteY, Math.Abs(y));
                        channels.MaximumAbsoluteZ = Math.Max(channels.MaximumAbsoluteZ, Math.Abs(z));
                    }
                    if (Math.Abs(weight) <= 1e-7f) continue;
                    if (item.control == null)
                    {
                        unknown[item.binding.path] = Math.Max(unknown.GetValueOrDefault(item.binding.path), Math.Abs(weight));
                        continue;
                    }
                    active.Add(item.binding.path);
                    if (animation == null) continue;
                    foreach (var delta in item.control.Bones)
                    {
                        positions[delta.Id] += delta.Position * weight;
                        rotations[delta.Id] += delta.Rotation * weight;
                        scales[delta.Id] += delta.Scale * weight;
                    }
                }
                if (animation == null) continue;
                foreach (var basis in BasePose)
                {
                    var track = tracks[basis.Id];
                    var position = positions[basis.Id];
                    // Config Euler vectors are authored in the same right-handed XYZ convention as FBX.
                    track.Translations.Add(new(time, new Vector3(-position.X, position.Y, position.Z)));
                    var authoredRotation = Numerics(Fbx.EulerToQuaternion(rotations[basis.Id]));
                    var rotation = System.Numerics.Quaternion.Normalize(rotationOffsets[basis.Id] * authoredRotation);
                    track.Rotations.Add(new(time, new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W)));
                    track.Scalings.Add(new(time, scales[basis.Id]));
                }
            }
            report.ActiveMappedControls = active.Select(hash => byPath[hash].Path).OrderBy(path => path, StringComparer.Ordinal).ToList();
            report.ActiveUnmappedControls = unknown.OrderBy(pair => pair.Key).Select(pair =>
                new EndfieldUnmappedSkeletalMorphControl { PathHash = pair.Key, MaximumAbsoluteWeight = pair.Value }).ToList();
            report.NonWeightControlChannels = nonWeight.Values.OrderBy(control => control.PathHash).ToList();
            if (nonWeight.Count > 0)
            {
                var controls = new EndfieldSkeletalMorphSourceControlModel(clip.m_Name, rate);
                foreach (var entry in mapped.Where(item => nonWeight.ContainsKey(item.binding.path)))
                {
                    string path = entry.control?.Path ?? "unknown/unknown_" + entry.binding.path;
                    var track = controls.AddControl(path);
                    for (int frame = 0; frame < frames; frame++)
                    {
                        float time = Math.Min(duration, frame / rate);
                        track.Translations.Add(new(time, new Vector3(-source.Value(entry.index * 3, time),
                            source.Value(entry.index * 3 + 1, time), source.Value(entry.index * 3 + 2, time))));
                    }
                }
                LastSourceControlModel = controls;
            }
            if (unknown.Count > 0)
                throw new NotSupportedException("Active skeletal morph controls have no avatar mapping: " + string.Join(", ", unknown.Keys));
            return true;
        }

        private static EndfieldSkeletalMorphBone ReadBone(IDictionary value) => new()
        {
            Id = Int(value["boneID"]), NameHash = UInt(value["boneNameHash"]),
            Position = Vector(Object(value["position"])), Rotation = Vector(Object(value["rotation"])), Scale = Vector(Object(value["scale"])),
        };
        private static Vector3 Vector(IDictionary value) => new(Convert.ToSingle(value["x"]), Convert.ToSingle(value["y"]), Convert.ToSingle(value["z"]));
        private static IDictionary Object(object value) => value as IDictionary ?? throw new InvalidDataException("Expected a skeletal morph object");
        private static IEnumerable<object> Array(object value) => (value as IEnumerable ?? throw new InvalidDataException("Expected a skeletal morph array")).Cast<object>();
        private static int Int(object value) => Convert.ToInt32(value);
        private static uint UInt(object value) => unchecked((uint)Convert.ToInt64(value));
        private static System.Numerics.Quaternion Numerics(Quaternion value) => new(value.X, value.Y, value.Z, value.W);
        public static uint Hash(string value)
        {
            var crc = new SevenZip.CRC();
            var bytes = Encoding.UTF8.GetBytes(value);
            crc.Update(bytes, 0, (uint)bytes.Length);
            return crc.GetDigest();
        }
    }

    public sealed class EndfieldSkeletalMorphBone
    {
        public string Name { get; set; }
        public int Id { get; set; }
        public uint NameHash { get; set; }
        public Vector3 Position { get; set; }
        public Vector3 Rotation { get; set; }
        public Vector3 Scale { get; set; }
    }
    public sealed class EndfieldSkeletalMorphControl
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public uint? PathHash { get; set; }
        public uint NameHash { get; set; }
        public uint TagHash { get; set; }
        public int Id { get; set; }
        public int PartType { get; set; }
        public List<EndfieldSkeletalMorphBone> Bones { get; set; }
        public int? ShaderVectorIndex { get; set; }
        public long? ShaderParameterReference { get; set; }
    }
    public sealed class EndfieldSkeletalMorphBakeReport
    {
        public string Configuration { get; set; }
        public string ConfigurationFile { get; set; }
        public long ConfigurationPathId { get; set; }
        public string Evaluation { get; } = "authored_position_x_weights_cubic_stream_sampled_additive_bone_trs";
        public int SourceControlBindings { get; set; }
        public int MappedControlBindings { get; set; }
        public int UnmappedControlBindings { get; set; }
        public int SampleCount { get; set; }
        public float SampleRate { get; set; }
        public float Duration { get; set; }
        public int BoneCount { get; set; }
        public string ReferencePoseHandling { get; } = "authored_control_deltas_retargeted_to_actual_target_bind_pose";
        public List<EndfieldSkeletalMorphReferenceDifference> ReferenceDifferences { get; set; } = new();
        public List<string> ShaderOnlyConfigurationControls { get; set; } = new();
        public List<string> ActiveMappedControls { get; set; } = new();
        public List<EndfieldUnmappedSkeletalMorphControl> ActiveUnmappedControls { get; set; } = new();
        public List<EndfieldNonWeightSkeletalMorphControl> NonWeightControlChannels { get; set; } = new();
        public string SourceControlUnits { get; } = "dimensionless_authored_control_values";
        public string SourceControlExportCoordinates { get; } = "right_handed_x_equals_negative_source_x_y_and_z_unchanged";
    }
    public sealed class EndfieldUnmappedSkeletalMorphControl
    {
        public uint PathHash { get; set; }
        public float MaximumAbsoluteWeight { get; set; }
    }
    public sealed class EndfieldSkeletalMorphReferenceDifference
    {
        public string Bone { get; set; }
        public float PositionDifference { get; set; }
        public float RotationDotDifference { get; set; }
        public float ScaleDifference { get; set; }
    }
    public sealed class EndfieldNonWeightSkeletalMorphControl
    {
        public uint PathHash { get; set; }
        public string Path { get; set; }
        public float MaximumAbsoluteY { get; set; }
        public float MaximumAbsoluteZ { get; set; }
        public string Handling { get; } = "preserved_xyz_on_supplemental_virtual_control_rig_bone_weights_use_x";
    }

    public sealed class EndfieldSkeletalMorphSourceControlModel : IImported
    {
        public ImportedFrame RootFrame { get; } = new() { Name = "FacialSourceControls", LocalRotation = Quaternion.Zero, LocalScale = Vector3.One };
        public List<ImportedMesh> MeshList => null;
        public List<ImportedMaterial> MaterialList { get; } = new();
        public List<ImportedTexture> TextureList { get; } = new();
        public List<ImportedKeyframedAnimation> AnimationList { get; }
        public List<ImportedMorph> MorphList { get; } = new();

        public EndfieldSkeletalMorphSourceControlModel(string name, float sampleRate)
        {
            AnimationList = new() { new() { Name = name + "_source_controls", SampleRate = sampleRate, TrackList = new() } };
        }

        public ImportedAnimationKeyframedTrack AddControl(string sourcePath)
        {
            var frame = RootFrame;
            foreach (string name in sourcePath.Split('/'))
            {
                var child = frame.FindChild(name, false);
                if (child == null)
                {
                    child = new ImportedFrame { Name = name, LocalRotation = Quaternion.Zero, LocalScale = Vector3.One };
                    frame.AddChild(child);
                }
                frame = child;
            }
            return AnimationList[0].FindTrack(frame.Path);
        }
    }
}

