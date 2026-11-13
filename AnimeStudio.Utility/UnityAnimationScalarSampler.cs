using System;
using System.Collections.Generic;
using System.IO;

namespace AnimeStudio
{
    /// <summary>Samples standard Unity streamed cubic, dense linear and constant animation scalar arrays.</summary>
    public sealed class UnityAnimationScalarSampler
    {
        private readonly Clip clip;
        private readonly Dictionary<int, List<(float time, float[] coefficients)>> streamed = new();
        private readonly int streamedCount, denseCount;
        public int CurveCount { get; }
        public int StreamedCurveCount => streamedCount;
        public int DenseCurveCount => denseCount;
        public int ConstantCurveCount => CurveCount - streamedCount - denseCount;

        public UnityAnimationScalarSampler(AnimationClip animation, int scalarCount)
        {
            ArgumentNullException.ThrowIfNull(animation);
            if (scalarCount < 0 || scalarCount > 1_000_000) throw new ArgumentOutOfRangeException(nameof(scalarCount));
            CurveCount = scalarCount;
            clip = animation.m_MuscleClip?.m_Clip ?? throw new InvalidDataException("Missing Unity animation muscle clip");
            if (clip.m_ACLClip.IsSet || EndfieldAclDecoder.HasData(animation))
                throw new NotSupportedException("Unity animation ACL source requires its native decoder");
            streamedCount = checked((int)clip.m_StreamedClip.curveCount);
            denseCount = checked((int)clip.m_DenseClip.m_CurveCount);
            if (streamedCount + denseCount + (clip.m_ConstantClip?.data.Length ?? 0) != scalarCount)
                throw new InvalidDataException("Unity animation binding/scalar count mismatch");
            var dense = clip.m_DenseClip;
            if (denseCount > 0 && (dense.m_FrameCount <= 0 || !float.IsFinite(dense.m_SampleRate) || dense.m_SampleRate <= 0 ||
                (long)dense.m_FrameCount * denseCount != dense.m_SampleArray.Length))
                throw new InvalidDataException("Invalid Unity dense animation dimensions or sample rate");
            foreach (var frame in clip.m_StreamedClip.ReadData())
            {
                if (!float.IsFinite(frame.time) || frame.time < 0) continue;
                foreach (var key in frame.keyList)
                {
                    if (key.index < 0 || key.index >= streamedCount) throw new InvalidDataException("Unity animation stream index is outside its scalar range");
                    if (!streamed.TryGetValue(key.index, out var keys)) streamed.Add(key.index, keys = new());
                    keys.Add((frame.time, key.coeff));
                }
            }
            foreach (var keys in streamed.Values) keys.Sort((left, right) => left.time.CompareTo(right.time));
        }
        public float Value(int index, float time)
        {
            if (index < 0 || index >= CurveCount) throw new ArgumentOutOfRangeException(nameof(index));
            if (!float.IsFinite(time)) throw new ArgumentOutOfRangeException(nameof(time));
            if (index < streamedCount)
            {
                if (!streamed.TryGetValue(index, out var keys) || keys.Count == 0) throw new InvalidDataException("Unity animation stream has no finite keys");
                int low = 0, high = keys.Count - 1;
                while (low < high) { int middle = (low + high + 1) / 2; if (keys[middle].time <= time) low = middle; else high = middle - 1; }
                var key = keys[low];
                if (time < key.time) return key.coefficients[3];
                float dt = time - key.time;
                return ((key.coefficients[0] * dt + key.coefficients[1]) * dt + key.coefficients[2]) * dt + key.coefficients[3];
            }
            index -= streamedCount;
            if (index < denseCount)
            {
                var dense = clip.m_DenseClip;
                float sample = Math.Clamp((time - dense.m_BeginTime) * dense.m_SampleRate, 0, dense.m_FrameCount - 1);
                int first = (int)sample, second = Math.Min(first + 1, dense.m_FrameCount - 1);
                float a = dense.m_SampleArray[first * denseCount + index], b = dense.m_SampleArray[second * denseCount + index];
                return a + (b - a) * (sample - first);
            }
            return clip.m_ConstantClip.data[index - denseCount];
        }

        public static int BindingWidth(GenericBinding binding) => binding.typeID == ClassIDType.Transform
            ? binding.attribute switch { 1 or 3 or 4 => 3, 2 => 4, _ => 1 } : 1;
    }

}
