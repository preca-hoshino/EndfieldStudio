using AnimeStudio;
using System.Text.Json;

namespace AnimeStudio.Endfield.Cli;

/// <summary>Preserves camera bindings independently of a character's skeleton.</summary>
internal static class EndfieldCameraAnimationExporter
{
    internal const uint FieldOfViewAttribute = 3138646591; // CRC32("field of view"), Unity's serialized Camera property.

    public static CameraAnimationDocument Export(AnimationClip clip, string path)
    {
        var document = Decode(clip);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(document, new JsonSerializerOptions
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        }));
        return document;
    }

    public static CameraAnimationDocument Decode(AnimationClip clip)
    {
        var bindings = clip.m_ClipBindingConstant?.genericBindings ?? throw new InvalidDataException("Camera clip has no typed bindings");
        if (!bindings.Any(binding => binding.typeID == ClassIDType.Camera))
            throw new InvalidDataException("Clip has no Camera binding");
        float duration = clip.m_MuscleClip?.m_StopTime ?? 0;
        float rate = clip.m_SampleRate;
        if (!float.IsFinite(duration) || duration < 0 || !float.IsFinite(rate) || rate <= 0 || rate > 1000 || duration * rate > 1_000_000)
            throw new InvalidDataException("Invalid or oversized camera sample grid");
        var document = new CameraAnimationDocument
        {
            Name = clip.m_Name, SerializedFile = clip.assetsFile?.fileName, PathId = clip.m_PathID,
            SampleRate = rate, Duration = duration,
            Bindings = bindings.Select(binding => new CameraAnimationBinding
            {
                ClassId = (int)binding.typeID, ClassName = binding.typeID.ToString(), PathHash = binding.path,
                Attribute = binding.attribute, Property = binding.typeID == ClassIDType.Camera && binding.attribute == FieldOfViewAttribute
                    ? "vertical_field_of_view_degrees" : null,
                Components = Width(binding), CustomType = binding.customType, IsIntCurve = binding.isIntCurve != 0,
                IsPPtrCurve = binding.isPPtrCurve != 0,
                Curves = Enumerable.Range(0, Width(binding)).Select(component => new CameraScalarCurve { Component = component }).ToList()
            }).ToList()
        };
        var byBinding = bindings.Select((binding, index) => (binding, target: document.Bindings[index])).ToDictionary(item => item.binding, item => item.target);
        UnityAnimationScalarSampler? standard = null;
        if (EndfieldAclDecoder.HasData(clip))
        {
            document.Storage = "endfield_acl";
            EndfieldAclDecoder.Process(clip, (binding, time, values, offset) =>
            {
                var target = byBinding[binding];
                for (int component = 0; component < target.Components; component++)
                    Add(target.Curves[component], time, values[offset + component], "linear");
            });
        }
        else
        {
            if (clip.m_Legacy) throw new NotSupportedException("Legacy camera animation requires explicit source curve conversion");
            document.Storage = "unity_streamed_dense_constant";
            var source = clip.m_MuscleClip?.m_Clip ?? throw new InvalidDataException("Camera clip has no standard curve data");
            standard = new UnityAnimationScalarSampler(clip, document.Bindings.Sum(binding => binding.Components));
            // Preserve original source storage as well as the sampled native-camera
            // motion. Cubic coefficients are kept without replacing them by tangents.
            document.SourceScalarData = new
            {
                StreamedCurveCount = source.m_StreamedClip.curveCount,
                StreamedFrames = source.m_StreamedClip.ReadData().Select(frame => new
                {
                    Time = frame.time,
                    Keys = frame.keyList.Select(key => new { Index = key.index, Value = key.value, Coefficients = key.coeff.ToArray() }).ToArray()
                }).ToArray(),
                Dense = new { FrameCount = source.m_DenseClip.m_FrameCount, CurveCount = source.m_DenseClip.m_CurveCount,
                    SampleRate = source.m_DenseClip.m_SampleRate, BeginTime = source.m_DenseClip.m_BeginTime,
                    Values = source.m_DenseClip.m_SampleArray.ToArray() },
                ConstantValues = source.m_ConstantClip?.data.ToArray() ?? []
            };
            foreach (var binding in document.Bindings) binding.Curves.Clear();
        }
        int scalarOffset = 0;
        foreach (var binding in document.Bindings)
        {
            foreach (var curve in binding.Curves)
            {
                curve.Keys = curve.Keys.OrderBy(key => key.Time).ToList();
                if (curve.Keys.Select(key => key.Time).Distinct().Count() != curve.Keys.Count)
                    throw new InvalidDataException("Camera curve contains duplicate sample times");
                if (curve.Keys.Count == 0 && !curve.InitialValue.HasValue)
                    throw new InvalidDataException("Camera binding component has no source values");
            }
            for (int frame = 0, count = checked((int)Math.Ceiling(duration * rate - 1e-4)); frame <= count; frame++)
            {
                float time = frame == count ? duration : Math.Min(frame / rate, duration);
                if (binding.Samples.Count > 0 && time == binding.Samples[^1].Time) continue;
                float[] values = standard is null ? binding.Curves.Select(curve => Evaluate(curve, time)).ToArray() :
                    Enumerable.Range(0, binding.Components).Select(component => standard.Value(scalarOffset + component, time)).ToArray();
                if (values.Any(value => !float.IsFinite(value))) throw new InvalidDataException("Non-finite decoded camera sample");
                binding.Samples.Add(new CameraAnimationSample { Time = time, Values = values });
            }
            scalarOffset += binding.Components;
            if (binding.Property == "vertical_field_of_view_degrees" && binding.Samples.Any(sample => sample.Values[0] <= 0 || sample.Values[0] >= 180))
                throw new InvalidDataException("Camera vertical field of view is outside (0,180) degrees");
        }
        return document;
    }

    internal static int Width(GenericBinding binding) => UnityAnimationScalarSampler.BindingWidth(binding);

    private static void Add(CameraScalarCurve curve, float time, float value, string interpolation, float[]? coefficients = null)
    {
        if (!float.IsFinite(time) || !float.IsFinite(value)) throw new InvalidDataException("Non-finite camera curve sample");
        if (coefficients is not null && (coefficients.Length != 4 || coefficients.Any(value => !float.IsFinite(value))))
            throw new InvalidDataException("Invalid camera streamed polynomial coefficients");
        curve.Keys.Add(new CameraScalarKey { Time = time, Value = value, Interpolation = interpolation, Coefficients = coefficients?.ToArray() });
    }

    internal static float Evaluate(CameraScalarCurve curve, float time)
    {
        if (curve.Keys.Count == 0 || time < curve.Keys[0].Time) return curve.InitialValue ?? curve.Keys[0].Value;
        int low = 0, high = curve.Keys.Count;
        while (low + 1 < high)
        {
            int middle = (low + high) / 2;
            if (curve.Keys[middle].Time <= time) low = middle; else high = middle;
        }
        var key = curve.Keys[low];
        float value = key.Value;
        if (low + 1 < curve.Keys.Count && time > key.Time)
        {
            float delta = time - key.Time;
            if (key.Interpolation == "polynomial" && key.Coefficients is { } c)
                value = ((c[0] * delta + c[1]) * delta + c[2]) * delta + c[3];
            else if (key.Interpolation == "linear")
                value += (curve.Keys[low + 1].Value - value) * delta / (curve.Keys[low + 1].Time - key.Time);
        }
        if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite camera curve evaluation");
        return value;
    }
}

internal sealed class CameraAnimationDocument
{
    public int Schema { get; set; } = 1;
    public string Name { get; set; } = "";
    public string? SerializedFile { get; set; }
    public long PathId { get; set; }
    public float SampleRate { get; set; }
    public float Duration { get; set; }
    public string Storage { get; set; } = "";
    public string CoordinateSystem { get; set; } = "Unity local left-handed coordinates; quaternion XYZW; field of view is vertical degrees. Path hash 0 is the clip's binding root. Runtime anchor transforms are not inferred.";
    public object? SourceScalarData { get; set; }
    public List<CameraAnimationBinding> Bindings { get; set; } = [];
}

internal sealed class CameraAnimationBinding
{
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public uint PathHash { get; set; }
    public uint Attribute { get; set; }
    public string? Property { get; set; }
    public int Components { get; set; }
    public byte CustomType { get; set; }
    public bool IsIntCurve { get; set; }
    public bool IsPPtrCurve { get; set; }
    public List<CameraScalarCurve> Curves { get; set; } = [];
    public List<CameraAnimationSample> Samples { get; set; } = [];
}

internal sealed class CameraScalarCurve
{
    public int Component { get; set; }
    public float? InitialValue { get; set; }
    public List<CameraScalarKey> Keys { get; set; } = [];
}

internal sealed class CameraScalarKey
{
    public float Time { get; set; }
    public float Value { get; set; }
    public string Interpolation { get; set; } = "";
    public float[]? Coefficients { get; set; }
}

internal sealed class CameraAnimationSample
{
    public float Time { get; set; }
    public float[] Values { get; set; } = [];
}
