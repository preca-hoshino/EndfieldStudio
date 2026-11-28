using System.Buffers.Binary;
using NumericsMatrix = System.Numerics.Matrix4x4;
using System.Text;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

internal sealed record SceneDraw(ulong Mesh, ulong Material, int Submesh);
internal sealed record ScenePlacement(uint Id, string Name, NumericsMatrix World, SceneDraw[] Draws);

internal static class StreamedSceneChunk
{
    private const int MaxDecodedBytes = 128 * 1024 * 1024;

    public static ScenePlacement[] Read(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length <= 4) throw new InvalidDataException("Missing scene chunk payload");
        int size = BinaryPrimitives.ReadInt32LittleEndian(encoded);
        if (size < 4 || size > MaxDecodedBytes) throw new InvalidDataException("Invalid scene chunk size");
        var data = new byte[size];
        try
        {
            if (AS.LZ4Inv.Instance.Decompress(encoded[4..], data) != size)
                throw new InvalidDataException("Truncated scene chunk payload");
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Invalid scene chunk compression", ex);
        }
        return ReadDecoded(data);
    }

    internal static ScenePlacement[] ReadDecoded(byte[] data)
    {
        var reader = new ChunkReader(data);
        int root = reader.Follow(0);
        var ids = reader.VectorField(root, 3, 4);
        var entities = reader.VectorField(root, 5, 4);
        var groupIds = reader.VectorField(root, 6, 4);
        var groups = reader.VectorField(root, 7, 4);
        if (ids.Count != entities.Count || groupIds.Count != groups.Count)
            throw new InvalidDataException("Scene chunk vectors have different lengths");
        var entityById = new Dictionary<uint, int>();
        for (int j = 0; j < ids.Count; j++)
            if (!entityById.TryAdd(reader.U32(ids.At(j)), reader.Follow(entities.At(j))))
                throw new InvalidDataException("Duplicate scene entity ID");
        var placements = new List<ScenePlacement>();
        var placed = new HashSet<uint>();
        for (int g = 0; g < groups.Count; g++)
        {
            var members = reader.VectorField(reader.Follow(groupIds.At(g)), 0, 4);
            int group = reader.Follow(groups.At(g));
            var columns = reader.VectorField(group, 3, 8);
            if (columns.Count == 0) continue;
            int componentData = reader.Follow(reader.RequiredField(group, 4, 4));
            var payload = reader.VectorField(componentData, 0, 1);
            int offset = 0;
            (int Start, int Stride) world = default, lod = default, draws = default, slots = default;
            for (int col = 0; col < columns.Count; col++)
            {
                int at = columns.At(col);
                int kind = reader.U16(at), stride = reader.U16(at + 2);
                if (stride == 0 || (long)stride * members.Count > payload.Count - offset)
                    throw new InvalidDataException("Scene component columns exceed group payload");
                var range = (payload.At(offset), stride);
                if (kind == 18) world = range;
                if (kind == 67) lod = range;
                if (kind is >= 8 and <= 16)
                {
                    if (slots.Stride != 0) throw new InvalidDataException("Multiple submesh descriptor columns in scene group");
                    slots = range;
                }
                if (kind is >= 68 and <= 76)
                {
                    if (draws.Stride != 0) throw new InvalidDataException("Multiple render descriptor columns in scene group");
                    draws = range;
                }
                offset += stride * members.Count;
            }
            if (offset != payload.Count) throw new InvalidDataException("Scene component columns do not cover group payload");
            if (draws.Stride == 0) continue;
            if (world.Stride != 256 || lod.Stride != 24 || draws.Stride < 48 || slots.Stride < 28)
                throw new InvalidDataException("Unsupported scene render component layout");
            for (int j = 0; j < members.Count; j++)
            {
                uint id = reader.U32(members.At(j));
                if (!entityById.TryGetValue(id, out int entity) || !placed.Add(id))
                    throw new InvalidDataException("Invalid scene render group membership");
                int renderAt = draws.Start + j * draws.Stride;
                uint count = reader.U32(renderAt);
                int lodAt = lod.Start + j * lod.Stride;
                int lodCount = data[lodAt], lod0 = data[lodAt + 16];
                if (lodCount is < 1 or > 8 || lod0 == 0 || lod0 > count || count > (draws.Stride - 8) / 40)
                    throw new InvalidDataException("Invalid scene LOD0 draw range");
                int slotAt = slots.Start + j * slots.Stride;
                if (reader.U32(slotAt) != count || count > (slots.Stride - 4) / 24)
                    throw new InvalidDataException("Scene renderer and submesh descriptor counts differ");
                var descriptors = new SceneDraw[lod0];
                for (int k = 0; k < lod0; k++)
                {
                    int at = renderAt + 8 + k * 40;
                    descriptors[k] = new(reader.U64(at + 8), reader.U64(at), reader.U16(slotAt + 6 + k * 24));
                }
                var matrix = reader.Matrix(world.Start + j * world.Stride);
                string name = reader.String(reader.Follow(reader.RequiredField(entity, 0, 4)));
                placements.Add(new(id, name, matrix, descriptors));
            }
        }
        return placements.ToArray();
    }

    private sealed class ChunkReader(byte[] data)
    {
        internal readonly record struct Range(int Start, int Count, int Stride)
        {
            public int At(int index) => Start + index * Stride;
        }

        private ReadOnlySpan<byte> Read(long offset, long size)
        {
            if (offset < 0 || size < 0 || offset > data.Length || size > data.Length - offset)
                throw new InvalidDataException("Scene chunk offset out of bounds");
            return data.AsSpan((int)offset, (int)size);
        }

        public ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(Read(at, 2));
        public uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(Read(at, 4));
        public ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(Read(at, 8));
        private float F32(int at) => BinaryPrimitives.ReadSingleLittleEndian(Read(at, 4));

        public int Follow(int field)
        {
            long target = field + (long)U32(field);
            if (target <= field) throw new InvalidDataException("Missing scene chunk offset");
            Read(target, 4);
            return (int)target;
        }

        private int Field(int table, int slot, int width)
        {
            long vtable = table - (long)unchecked((int)U32(table));
            Read(vtable, 4);
            int v = (int)vtable;
            int length = U16(v), tableSize = U16(v + 2), index = 4 + 2 * slot;
            if (length < 4 || (length & 1) != 0 || tableSize < 4)
                throw new InvalidDataException("Invalid scene chunk table layout");
            Read(v, length);
            Read(table, tableSize);
            int offset = index + 2 <= length ? U16(v + index) : 0;
            if (offset == 0) return 0;
            if (offset < 4 || offset + width > tableSize)
                throw new InvalidDataException($"Invalid scene chunk field {slot} at {table}: {offset}+{width} exceeds {tableSize}");
            return table + offset;
        }

        public int RequiredField(int table, int slot, int width) => Field(table, slot, width) is int at && at != 0
            ? at : throw new InvalidDataException("Missing required scene chunk field");

        public Range VectorField(int table, int slot, int stride)
        {
            int field = Field(table, slot, 4);
            return field == 0 ? new(0, 0, stride) : Vector(Follow(field), stride);
        }

        public Range Vector(int at, int stride)
        {
            uint count = U32(at);
            Read(at + 4L, (long)count * stride);
            return new(at + 4, (int)count, stride);
        }

        public string String(int at)
        {
            var range = Vector(at, 1);
            return Encoding.UTF8.GetString(Read(range.Start, range.Count));
        }

        public NumericsMatrix Matrix(int at)
        {
            Span<float> m = stackalloc float[16];
            for (int j = 0; j < m.Length; j++)
            {
                m[j] = F32(at + 4 * j);
                if (!float.IsFinite(m[j])) throw new InvalidDataException("Non-finite scene world matrix");
            }
            if (m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1)
                throw new InvalidDataException("Non-affine scene world matrix");
            // Unity column-major becomes System.Numerics' row-vector matrix without reordering.
            return new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
                m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
        }
    }
}
