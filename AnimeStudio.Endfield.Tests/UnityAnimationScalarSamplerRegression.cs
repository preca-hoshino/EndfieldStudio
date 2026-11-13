using System.Runtime.CompilerServices;
using AnimeStudio;

internal static class UnityAnimationScalarSamplerRegression
{
    public static void Run()
    {
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, System.Text.Encoding.UTF8, true))
        {
            writer.Write(0f); writer.Write(1); writer.Write(0);
            writer.Write(0f); writer.Write(1f); writer.Write(0f); writer.Write(0f); // x=t*t
            writer.Write(1f); writer.Write(1); writer.Write(0);
            writer.Write(0f); writer.Write(0f); writer.Write(0f); writer.Write(1f);
        }
        var raw = bytes.ToArray(); var words = new uint[raw.Length / 4];
        Buffer.BlockCopy(raw, 0, words, 0, raw.Length);
        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.m_MuscleClip = new ClipMuscleConstant { m_Clip = new Clip
        {
            m_StreamedClip = new StreamedClip { curveCount = 1, data = words },
            m_DenseClip = new DenseClip { m_CurveCount = 1, m_FrameCount = 2, m_SampleRate = 2, m_BeginTime = 0, m_SampleArray = [10, 20] },
            m_ConstantClip = new ConstantClip { data = [7] },
        } };
        var source = new UnityAnimationScalarSampler(clip, 3);
        Check(source.Value(0, 0.5f) == 0.25f && source.Value(0, 1.5f) == 1,
            "Streamed cubic coefficients must preserve easing and final constant segments");
        Check(source.Value(1, 0.25f) == 15 && source.Value(1, -1) == 10 && source.Value(1, 2) == 20,
            "Dense curves must interpolate their sample grid and hold both boundaries");
        Check(source.Value(2, 0.75f) == 7 && source.CurveCount == 3 && source.StreamedCurveCount == 1 &&
            source.DenseCurveCount == 1 && source.ConstantCurveCount == 1, "Constant curves and scalar layout must remain distinct");
        Check(UnityAnimationScalarSampler.BindingWidth(new GenericBinding { typeID = ClassIDType.Transform, attribute = 2 }) == 4 &&
            UnityAnimationScalarSampler.BindingWidth(new GenericBinding { typeID = ClassIDType.Transform, attribute = 1 }) == 3 &&
            UnityAnimationScalarSampler.BindingWidth(new GenericBinding { typeID = ClassIDType.Camera, attribute = 1 }) == 1,
            "Transform vectors/quaternions and camera scalar properties require different scalar widths");
        Throws(() => new UnityAnimationScalarSampler(clip, 4), "Binding/scalar mismatches must be rejected");
        Throws(() => source.Value(-1, 0), "Negative scalar indexes must be rejected");
        Throws(() => source.Value(3, 0), "Scalar indexes outside the source layout must be rejected");
        Throws(() => source.Value(0, float.NaN), "Nonfinite query times must be rejected");
        clip.m_MuscleClip.m_Clip.m_DenseClip.m_FrameCount = 3;
        Throws(() => new UnityAnimationScalarSampler(clip, 3), "Truncated dense arrays must be rejected before sampling");
        Console.WriteLine("PASS: shared Unity scalar cubic/dense/constant sampling, binding widths, boundary holds, layout and input bounds");
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Throws(Action action, string message)
    {
        try { action(); } catch (InvalidDataException) { return; } catch (ArgumentException) { return; }
        throw new InvalidOperationException(message);
    }
}
