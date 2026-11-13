using System.Collections;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using AnimeStudio;

internal static class SkeletalMorphRegression
{
    public static void Run()
    {
        IDictionary Obj(params (string key, object value)[] pairs)
        {
            var result = new OrderedDictionary();
            foreach (var pair in pairs) result.Add(pair.key, pair.value);
            return result;
        }
        IDictionary Vec(float x, float y, float z) => Obj(("x", x), ("y", y), ("z", z));
        IDictionary Bone(float px, float rz, float sx) => Obj(("boneID", 56), ("boneNameHash", unchecked((int)EndfieldSkeletalMorphConfig.Hash("Jaw"))),
            ("position", Vec(px, 2, 3)), ("rotation", Vec(0, 0, rz)), ("scale", Vec(sx, 1, 1)));
        string controlName = "mouth_test_ctrl";
        var delta = Obj(("boneID", 56), ("boneNameHash", unchecked((int)EndfieldSkeletalMorphConfig.Hash("Jaw"))),
            ("position", Vec(2, 0, 0)), ("rotation", Vec(0, 0, 90)), ("scale", Vec(0.5f, 0, 0)));
        var mapping = Obj(("id", 0), ("nameHash", unchecked((int)EndfieldSkeletalMorphConfig.Hash(controlName))),
            ("tagHash", 1), ("partType", 16), ("bones", new object[] { delta }));
        var data = Obj(("allBoneNames", new object[] { "Jaw" }), ("basePoseConfig", new object[] { Bone(1, 0, 1) }),
            ("morphMappingNames", new object[] { controlName }), ("morphMappingCfgs", new object[] { Obj(("rid", 1L)) }));
        var references = Obj(("RefIds", new object[] { Obj(("rid", 1L), ("data", mapping)) }));
        IDictionary tree = Obj(("m_Name", "synthetic-avatar"), ("data", data), ("references", references));
        var config = EndfieldSkeletalMorphConfig.FromTypeTree(tree);
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.WriteLine("PASS: skeletal face config parsing; native FBX bone bake requires Windows x64");
            return;
        }
        var root = new ImportedFrame { Name = "Root" };
        root.AddChild(new ImportedFrame { Name = "Jaw", LocalPosition = new Vector3(-1, 2, 3), LocalRotation = Quaternion.Zero, LocalScale = Vector3.One });
        config.Bind(root);
        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.m_Name = "original-synthetic-cubic-face";
        clip.m_SampleRate = 4;
        clip.m_MuscleClip = new ClipMuscleConstant
        {
            m_StartTime = 0, m_StopTime = 1,
            m_Clip = new Clip
            {
                m_StreamedClip = new StreamedClip { curveCount = 3, data = Stream() },
                m_DenseClip = new DenseClip { m_CurveCount = 0, m_FrameCount = 0, m_SampleArray = [] },
                m_ConstantClip = new ConstantClip { data = [0, 0, 0] },
            },
        };
        clip.m_ClipBindingConstant = new() { genericBindings = [
            new GenericBinding { typeID = ClassIDType.Transform, attribute = 1, path = EndfieldSkeletalMorphConfig.Hash("mouth_ctrls/" + controlName) },
            new GenericBinding { typeID = ClassIDType.Transform, attribute = 1, path = 987654321 },
        ] };
        var animation = new ImportedKeyframedAnimation { Name = clip.m_Name, TrackList = [], SampleRate = 4 };
        Check(config.TryBake(clip, animation, out var report), "Virtual control paths must resolve through the authored control category");
        var track = animation.TrackList.Single();
        // The synthetic source is x=t^2. At t=.5 the true cubic value .25
        // differs from linear key interpolation .5, so this checks the source evaluator.
        Check(track.Path == "Root/Jaw" && track.Translations.Count == 5 && Math.Abs(track.Translations[2].value.X + 1.5f) < 0.0001f,
            "Cubic source control weights must be sampled before applying additive bone positions");
        Check(Math.Abs(track.Scalings[2].value.X - 1.125f) < 0.0001f && Math.Abs(track.Rotations[2].value.Z - MathF.Sin(MathF.PI / 16)) < 0.0001f,
            "Additive scale and authored XYZ rotation must preserve their source values and export handedness");
        Check(report.SourceControlBindings == 2 && report.MappedControlBindings == 1 && report.UnmappedControlBindings == 1 &&
            report.ActiveMappedControls.Single() == "mouth_ctrls/mouth_test_ctrl" && report.ActiveUnmappedControls.Count == 0,
            "Zero unknown controls must be reported separately from mapped active controls");
        root[0].LocalPosition = new Vector3(-11, 2, 3);
        root[0].LocalRotation = Fbx.EulerToQuaternion(new Vector3(0, 45, 0));
        config.Bind(root);
        var retargeted = new ImportedKeyframedAnimation { TrackList = [] };
        config.TryBake(clip, retargeted, out var retargetReport);
        Check(Math.Abs(retargeted.TrackList.Single().Translations[2].value.X + 11.5f) < 0.0001f &&
            Math.Abs(Quaternion.Dot(retargeted.TrackList.Single().Rotations[0].value, root[0].LocalRotation)) > 0.99999f &&
            Math.Abs(retargetReport.ReferenceDifferences.Single().PositionDifference - 10) < 0.0001f,
            "Retargeting must retain the actual target bind position and rotation while reporting source baseline drift");
        clip.m_MuscleClip.m_Clip.m_ConstantClip.data[0] = 0.2f;
        Throws(() => config.TryBake(clip, new ImportedKeyframedAnimation { TrackList = [] }, out _),
            "A nonzero unknown control must be rejected instead of silently disappearing");
        clip.m_MuscleClip.m_Clip.m_ConstantClip.data[0] = 0;
        clip.m_MuscleClip.m_Clip.m_ConstantClip.data[1] = 0.1f;
        config.InspectSource(clip, out var nonWeightReport);
        var preserved = config.LastSourceControlModel;
        Check(nonWeightReport.NonWeightControlChannels.Single().MaximumAbsoluteY == 0.1f && preserved != null &&
            preserved.AnimationList[0].TrackList.Single().Translations.All(key => Math.Abs(key.value.Y - 0.1f) < 0.0001f),
            "Non-weight Y/Z channels must be reported and preserved on a separate editable source-control rig");
        Check(!Newtonsoft.Json.JsonConvert.SerializeObject(config).Contains("LastSourceControlModel", StringComparison.Ordinal) &&
            !System.Text.Json.JsonSerializer.Serialize(config).Contains("LastSourceControlModel", StringComparison.Ordinal),
            "Source control hierarchy must stay outside configuration JSON so parent links cannot introduce reference cycles");
        root.AddChild(new ImportedFrame { Name = "Jaw" });
        Throws(() => config.Bind(root), "Repeated target bone names must not select an arbitrary hierarchy");
        Console.WriteLine("PASS: skeletal face config references, exact category hashes, cubic weight sampling, additive bone TRS, zero/active unknown controls, ambiguous bone rejection");
    }

    private static uint[] Stream()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Frame(float time, float x, float quadratic)
        {
            writer.Write(time); writer.Write(3);
            for (int axis = 0; axis < 3; axis++)
            {
                writer.Write(axis); writer.Write(0f); writer.Write(axis == 0 ? quadratic : 0f);
                writer.Write(0f); writer.Write(axis == 0 ? x : 0f);
            }
        }
        Frame(0, 0, 1); Frame(1, 1, 0);
        var bytes = stream.ToArray();
        var result = new uint[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
        return result;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Throws(Action action, string message)
    {
        try { action(); } catch (InvalidDataException) { return; } catch (NotSupportedException) { return; }
        throw new InvalidOperationException(message);
    }
}
