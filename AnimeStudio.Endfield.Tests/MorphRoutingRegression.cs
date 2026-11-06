using System.Reflection;
using System.Runtime.CompilerServices;
using AnimeStudio;

internal static class MorphRoutingRegression
{
    public static void Run()
    {
        var model = new ModelConverter("Root", [], new ModelConverter.Options(), []);
        model.RootFrame.AddChild(new ImportedFrame { Name = "FaceA" });
        model.RootFrame.AddChild(new ImportedFrame { Name = "FaceB" });
        model.RootFrame.AddChild(new ImportedFrame { Name = "Other" });
        foreach (string path in new[] { "Root/FaceA", "Root/FaceB" })
            model.MorphList.Add(new ImportedMorph { Path = path, Channels = [new ImportedMorphChannel { Name = "Smile", KeyframeList = [] }] });
        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.m_Name = "synthetic-facial-clip";
        clip.m_SampleRate = 30;
        clip.m_Legacy = true;
        clip.m_CompressedRotationCurves = [];
        clip.m_RotationCurves = [];
        clip.m_PositionCurves = [];
        clip.m_ScaleCurves = [];
        clip.m_EulerCurves = [];
        var curve = new FloatCurve("FaceB", "blendShape.Face.Smile", ClassIDType.SkinnedMeshRenderer, null!);
        curve.curve.m_Curve.Add(new Keyframe<Float>(0, 0, 0, 0, 0));
        curve.curve.m_Curve.Add(new Keyframe<Float>(1, 100, 0, 0, 0));
        clip.m_FloatCurves = [curve];
        var animation = model.ConvertSingleAnimation(clip);
        Check(animation.TrackList.Single().Path == "Root/FaceB" && animation.TrackList.Single().BlendShape.ChannelName == "Smile",
            "Legacy facial curves must target the bound renderer when LOD meshes share a channel name");
        curve.path = "Other";
        Check(model.ConvertSingleAnimation(clip).TrackList.Count == 0,
            "A renderer without a matching morph channel cannot redirect a curve onto another mesh");
        curve.path = "missing";
        Check(model.ConvertSingleAnimation(clip).TrackList.Count == 0,
            "An unresolved renderer path with duplicate channel names cannot choose an arbitrary LOD");
        model.MorphList.RemoveAt(0);
        Check(model.ConvertSingleAnimation(clip).TrackList.Single().Path == "Root/FaceB",
            "A missing renderer path may recover a uniquely named morph channel");

        if (OperatingSystem.IsWindows() && Environment.Is64BitProcess)
        {
            // The first scalar track is the original synthetic root X=0,1,2;
            // reuse it as a face weight to exercise ACL float binding routing.
            var buffer = (AnimClipAclCompressedBuffer)RuntimeHelpers.GetUninitializedObject(typeof(AnimClipAclCompressedBuffer));
            buffer.TransformBufferData = [];
            buffer.RootMotionBufferData = [];
            buffer.FloatBufferData = Convert.FromBase64String("cgAAAJslIyERrBGsCgAAAAcAAAADAAAAAADwQQAAAAARAAAAFAAAABwAAAA0AAAAPAAAABEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIA/AAAAAAAAAEAAAEAAP//gAAAAAAAAAAAAAAAAAAAA");
            buffer.FloatCurveCount = 7;
            buffer.m_ConstantIndexs = [];
            buffer.m_ConstantValues = [];
            buffer.m_DefaultIndexs = [];
            clip.m_AclCompressedBuffer = buffer;
            clip.m_Legacy = false;
            var channels = (Dictionary<uint, string>)typeof(ModelConverter).GetField("morphChannelNames", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
            channels[123] = "blendShape.Face.Smile";
            var paths = (Dictionary<uint, string>)typeof(ModelConverter).GetField("bonePathHash", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
            paths[456] = "Root/FaceB";
            clip.m_ClipBindingConstant = new() { genericBindings = [new GenericBinding { typeID = ClassIDType.SkinnedMeshRenderer, path = 456, attribute = 123 },
                ..Enumerable.Range(0, 6).Select(index => new GenericBinding { typeID = ClassIDType.Animator, attribute = (uint)index })] };
            animation = model.ConvertSingleAnimation(clip);
            var faceTrack = animation.TrackList.Single();
            Check(faceTrack.Path == "Root/FaceB" && faceTrack.BlendShape.ChannelName == "Smile" && faceTrack.BlendShape.Keyframes.Count == 3 &&
                Math.Abs(faceTrack.BlendShape.Keyframes[^1].value - 2) < 0.0001f,
                "ACL facial scalar tracks must preserve hash-resolved renderer paths, channel names, and decoded keyframes");
        }
        Console.WriteLine("PASS: legacy and ACL morph routing, duplicate LOD channels, dotted shape names, and ambiguous binding rejection");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
