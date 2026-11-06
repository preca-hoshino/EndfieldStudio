using AnimeStudio.PInvoke;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AnimeStudio
{
    /// <summary>Decodes Endfield ACL 2.x buffers and reconnects their samples to Unity bindings.</summary>
    public static class EndfieldAclDecoder
    {
        public static bool HasData(AnimationClip clip) => clip.m_AclCompressedBuffer is { } buffer &&
            (buffer.TransformBufferData.Length > 0 || buffer.RootMotionBufferData.Length > 0 || buffer.FloatBufferData.Length > 0 || buffer.m_ConstantIndexs.Length > 0 || buffer.m_DefaultIndexs.Length > 0);

        // Values are borrowed for the duration of the callback. Transform values retain
        // Unity's coordinate system; the existing model exporter converts handedness.
        public static DecodedTracks Process(AnimationClip clip, Action<GenericBinding, float, float[], int> sample)
        {
            var buffer = clip.m_AclCompressedBuffer ?? throw new InvalidDataException("Missing Endfield ACL buffer");
            var bindings = clip.m_ClipBindingConstant?.genericBindings ?? throw new InvalidDataException("Missing Endfield ACL bindings");
            var constants = buffer.m_ConstantIndexs.Select(index => (int)index).ToHashSet();
            var defaults = buffer.m_DefaultIndexs.Select(index => (int)index).ToHashSet();
            float stopTime = clip.m_MuscleClip?.m_StopTime ?? 0;
            var rootMotion = DecodeRootMotion(clip);
            if (rootMotion != null && buffer.TransformBufferData.Length == 0)
                throw new InvalidDataException("Root-motion-only Endfield clip has no skeletal transform track map");

            if (buffer.TransformBufferData.Length > 0)
            {
                var transforms = Decode(buffer.TransformBufferData, 12);
                if (transforms.Tracks != buffer.OutputTrackCount) throw new InvalidDataException("Endfield ACL transform track count disagrees with its binding masks");
                // The auxiliary humanoid buffer has its own sample grid. Looping
                // clips can omit its duplicate endpoint, and its sample rate can
                // differ from the skeletal tracks. Decode validates both grids
                // independently; only skeletal times drive the exported bones.
                foreach (ushort rootIndex in new[] { buffer.RootPosIndex, buffer.RootRotIndex, buffer.RootScaleIndex })
                    if (rootIndex != ushort.MaxValue && rootIndex >= transforms.Tracks)
                        throw new InvalidDataException("Endfield ACL root transform index is outside the skeletal track map");
                int maskStride = (transforms.Tracks + 7) / 8;
                if (buffer.TransformSubTrackMasks.Length < maskStride * 3) throw new InvalidDataException("Truncated Endfield ACL transform masks");
                var pathByTrack = new uint?[transforms.Tracks];
                for (int plane = 0; plane < 3; plane++)
                {
                    uint attribute = (uint)(plane + 1); // position, quaternion, scale
                    var matched = bindings.Select((binding, index) => (binding, index))
                        .Where(item => item.binding.typeID == ClassIDType.Transform && item.binding.attribute == attribute).ToArray();
                    int bindingIndex = 0;
                    for (int track = 0; track < transforms.Tracks; track++)
                    {
                        // Endfield stores each plane byte-aligned, with the first
                        // track in the most significant bit of each byte.
                        if ((buffer.TransformSubTrackMasks[plane * maskStride + track / 8] & (0x80 >> (track % 8))) == 0) continue;
                        if (bindingIndex >= matched.Length) throw new InvalidDataException("Endfield ACL mask contains more tracks than its Unity bindings");
                        var (binding, index) = matched[bindingIndex++];
                        if (pathByTrack[track].HasValue && pathByTrack[track].Value != binding.path)
                            throw new InvalidDataException("Endfield ACL transform mask maps different bone paths onto the same track");
                        pathByTrack[track] = binding.path;
                        if (constants.Contains(index) || defaults.Contains(index)) continue;
                        int component = plane == 0 ? 4 : plane == 1 ? 0 : 7;
                        for (int frame = 0; frame < transforms.Frames; frame++)
                            sample(binding, frame / transforms.SampleRate, transforms.Values, (frame * transforms.Tracks + track) * 10 + component);
                    }
                    if (bindingIndex != matched.Length) throw new InvalidDataException("Endfield ACL mask contains fewer tracks than its Unity bindings");
                }
            }

            if (buffer.FloatBufferData.Length > 0)
            {
                var floats = Decode(buffer.FloatBufferData, 0);
                var matched = bindings.Select((binding, index) => (binding, index))
                    .Where(item => item.binding.typeID != ClassIDType.Transform).ToArray();
                if (floats.Tracks != matched.Length || floats.Tracks != buffer.FloatCurveCount)
                    throw new InvalidDataException("Endfield ACL float track count disagrees with its Unity bindings");
                for (int track = 0; track < floats.Tracks; track++)
                {
                    var (binding, index) = matched[track];
                    if (constants.Contains(index) || defaults.Contains(index)) continue;
                    for (int frame = 0; frame < floats.Frames; frame++)
                        sample(binding, frame / floats.SampleRate, floats.Values, frame * floats.Tracks + track);
                }
            }

            int valueOffset = 0;
            foreach (ushort index in buffer.m_ConstantIndexs)
            {
                if (index >= bindings.Count) throw new InvalidDataException("Endfield ACL constant binding is out of range");
                var binding = bindings[index];
                int count = Components(binding);
                if (valueOffset + count > buffer.m_ConstantValues.Length) throw new InvalidDataException("Truncated Endfield ACL constant values");
                sample(binding, 0, buffer.m_ConstantValues, valueOffset);
                if (stopTime > 0) sample(binding, stopTime, buffer.m_ConstantValues, valueOffset);
                valueOffset += count;
            }
            if (valueOffset != buffer.m_ConstantValues.Length) throw new InvalidDataException("Unused Endfield ACL constant values");
            foreach (ushort index in buffer.m_DefaultIndexs)
            {
                if (index >= bindings.Count) throw new InvalidDataException("Endfield ACL default binding is out of range");
                var binding = bindings[index];
                var values = new float[Components(binding)];
                if (binding.typeID == ClassIDType.Transform && binding.attribute == 2) values[3] = 1;
                if (binding.typeID == ClassIDType.Transform && binding.attribute == 3) Array.Fill(values, 1f);
                sample(binding, 0, values, 0);
                if (stopTime > 0) sample(binding, stopTime, values, 0);
            }
            // Endfield already bakes root displacement into the transform tracks
            // identified by RootPosIndex/RootRotIndex. The scalar root buffer also
            // contains runtime humanoid body/foot values. Returning it preserves
            // access to those auxiliary samples without applying motion twice.
            return rootMotion;
        }

        public static DecodedTracks DecodeRootMotion(AnimationClip clip)
        {
            var buffer = clip.m_AclCompressedBuffer;
            if (buffer == null || buffer.RootMotionBufferData.Length == 0) return null;
            var decoded = Decode(buffer.RootMotionBufferData, 0);
            if (decoded.Tracks != buffer.RootTrackCount)
                throw new InvalidDataException("Endfield ACL root-motion track count disagrees with its header");
            return decoded;
        }

        private static int Components(GenericBinding binding) => binding.typeID == ClassIDType.Transform
            ? binding.attribute == 2 ? 4 : binding.attribute is 1 or 3 or 4 ? 3 : 1 : 1;

        public sealed record DecodedTracks(int Tracks, int Frames, float SampleRate, float[] Values);

        /// <summary>Decodes validated ACL 2.x qvvf (12) or float1f (0) samples.</summary>
        public static DecodedTracks Decode(byte[] data, byte expectedType)
        {
            if (data.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)) != 0xac11ac11)
                throw new InvalidDataException("Invalid Endfield ACL header");
            if (data[15] != expectedType) throw new InvalidDataException("Unexpected Endfield ACL track type");
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data);
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12));
            if (size < 52 || size > data.Length || version < 7 || version > 10 || data[14] != 0)
                throw new InvalidDataException("Truncated or unsupported Endfield ACL buffer");
            int tracks = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16)));
            int frames = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20)));
            float sampleRate = BitConverter.ToSingle(data, 24);
            if (tracks < 1 || frames < 1 || !float.IsFinite(sampleRate) || sampleRate <= 0)
                throw new InvalidDataException("Invalid Endfield ACL sample dimensions");
            if (tracks > 1_000_000 || frames > 10_000_000)
                throw new InvalidDataException("Endfield ACL sample dimensions exceed the decode limit");
            if (!float.IsFinite((frames - 1) / sampleRate))
                throw new InvalidDataException("Endfield ACL sample times exceed the finite keyframe range");
            long valueCount = (long)tracks * frames * (expectedType == 12 ? 10 : 1);
            if (valueCount > 128 * 1024 * 1024 || data.Length > 512 * 1024 * 1024)
                throw new InvalidDataException("Endfield ACL buffer exceeds the 512 MiB per-buffer decode limit");
            var values = new float[(int)valueCount];
            var error = new StringBuilder(1024);
            if (Native.Decode(data, (uint)data.Length, values, (uint)values.Length, error, (uint)error.Capacity) == 0)
                throw new InvalidDataException("Endfield ACL decompression failed: " + error);
            if (values.Any(value => !float.IsFinite(value))) throw new InvalidDataException("Endfield ACL decompression produced non-finite keyframes");
            return new DecodedTracks(tracks, frames, sampleRate, values);
        }

        private static class Native
        {
            static Native() { DllLoader.PreloadDll("endfieldacl"); }
            [DllImport("endfieldacl", CallingConvention = CallingConvention.Cdecl, EntryPoint = "EndfieldAclDecode", CharSet = CharSet.Ansi)]
            internal static extern int Decode(byte[] data, uint length, [Out] float[] values, uint capacity, StringBuilder error, uint errorCapacity);
        }
    }
}
