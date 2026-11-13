using System.Runtime.CompilerServices;
using System.Text;
using AnimeStudio;
using AnimeStudio.Endfield.Cli;

internal static class CameraAnimationRegression
{
    public static void Run()
    {
        var crc = new SevenZip.CRC();
        byte[] property = Encoding.UTF8.GetBytes("field of view");
        crc.Update(property, 0, (uint)property.Length);
        Check(crc.GetDigest() == EndfieldCameraAnimationExporter.FieldOfViewAttribute,
            "Camera FOV must use Unity's exact serialized property CRC, rather than an inferred scalar meaning");
        var clip = Fixture();
        var document = EndfieldCameraAnimationExporter.Decode(clip);
        Check(document.Bindings.Count == 4 && document.SourceScalarData is not null &&
            document.Storage == "unity_streamed_dense_constant", "Camera export must preserve typed bindings and original scalar storage");
        Check(document.Bindings.All(binding => binding.Samples.Count == 3), "All camera components use the source frame grid including both endpoints");
        Check(document.Bindings[0].Samples[1].Values.SequenceEqual(new[] { 2.5f, 3.5f, 4.5f }) &&
            document.Bindings[1].Samples[1].Values.Length == 4 &&
            document.Bindings[2].Samples[1].Values.SequenceEqual(new[] { 50f }) &&
            document.Bindings[3].Samples.All(sample => sample.Values.SequenceEqual(new[] { 7f })),
            "Position, quaternion, FOV and constant Animator scalars must keep independent offsets and values");
        Check(document.Bindings[2].Property == "vertical_field_of_view_degrees" && document.Bindings[3].Property is null,
            "Only the proven Camera property receives an FOV meaning");
        string directory = Path.Combine(Path.GetTempPath(), "endfield-camera-" + Guid.NewGuid().ToString("N"));
        try
        {
            var report = new CharacterAnimationExportEntry { Name = clip.m_Name };
            CharacterModelExporter.ExportCameraAnimation(clip, report, Path.Combine(directory, "animations"), directory,
                clip.m_Name);
            using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, report.CameraAnimationFile!)));
            Check(report.CameraSampleCount == 27 && report.Duration == 1 && report.Keyframes == 0 &&
                saved.RootElement.GetProperty("Bindings")[2].GetProperty("Samples")[1].GetProperty("Values")[0].GetSingle() == 50,
                "CLI camera sidecars must contain real decoded samples with an auditable reference, not pretend to be bone FBX keyframes");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        clip.m_SampleRate = 60;
        clip.m_MuscleClip.m_StopTime = 1.0000001f;
        document = EndfieldCameraAnimationExporter.Decode(clip);
        Check(document.Bindings[0].Samples.Count == 61 && document.Bindings[0].Samples[^1].Time == clip.m_MuscleClip.m_StopTime,
            "Floating-point clip endpoints must survive without creating duplicate near-identical native keyframes");
        clip = Fixture();
        clip.m_MuscleClip.m_Clip.m_DenseClip.m_SampleArray[7] = 200;
        Reject(() => EndfieldCameraAnimationExporter.Decode(clip), "Invalid vertical FOV must fail explicitly");
        clip = Fixture();
        clip.m_ClipBindingConstant.genericBindings[2].typeID = ClassIDType.Animator;
        Reject(() => EndfieldCameraAnimationExporter.Decode(clip), "A clip without a Camera binding must not be classified as a camera animation");
        clip = Fixture();
        clip.m_MuscleClip.m_Clip.m_DenseClip.m_SampleArray[0] = float.NaN;
        Reject(() => EndfieldCameraAnimationExporter.Decode(clip), "Nonfinite source camera transforms must be rejected");
        Console.WriteLine("PASS: decoded camera typed offsets, original scalar metadata, exact vertical-FOV CRC, frame endpoints and invalid source values");
    }

    private static AnimationClip Fixture()
    {
        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.m_Name = "OriginalCameraFixture";
        clip.m_SampleRate = 2;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = new()
            {
                new() { typeID = ClassIDType.Transform, attribute = 1 },
                new() { typeID = ClassIDType.Transform, attribute = 2 },
                new() { typeID = ClassIDType.Camera, attribute = EndfieldCameraAnimationExporter.FieldOfViewAttribute },
                new() { typeID = ClassIDType.Animator, attribute = 123456 },
            }
        };
        clip.m_MuscleClip = new ClipMuscleConstant
        {
            m_StopTime = 1,
            m_Clip = new Clip
            {
                m_StreamedClip = new StreamedClip { curveCount = 0, data = [] },
                m_DenseClip = new DenseClip
                {
                    m_CurveCount = 8, m_FrameCount = 2, m_SampleRate = 1, m_BeginTime = 0,
                    m_SampleArray = [1, 2, 3, 0, 0, 0, 1, 40, 4, 5, 6, 0, 0.70710677f, 0, 0.70710677f, 60]
                },
                m_ConstantClip = new ConstantClip { data = [7] },
            }
        };
        return clip;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }
}
