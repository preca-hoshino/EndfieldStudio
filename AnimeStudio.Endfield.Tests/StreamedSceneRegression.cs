using System.Buffers.Binary;
using System.Text;
using AnimeStudio.Endfield.Cli;

internal static class StreamedSceneRegression
{
    public static void Run()
    {
        byte[] fixture = Chunk();
        // A literal-only LZ4Inv block, with a length extension and size prefix.
        byte[] encoded = new byte[fixture.Length + 9];
        BinaryPrimitives.WriteInt32LittleEndian(encoded, fixture.Length);
        encoded[4] = 0x33;
        encoded[5] = 255;
        encoded[6] = 255;
        encoded[7] = 255;
        encoded[8] = (byte)(fixture.Length - 15 - 3 * 255);
        fixture.CopyTo(encoded, 9);
        var placement = StreamedSceneChunk.Read(encoded).Single();
        Check(placement.Id == 42 && placement.Name == "Fixture", "Group membership resolves the entity by ID");
        Check(placement.Draws.SequenceEqual(new[] { new SceneDraw(11, 12, 2) }), "Use the serialized submesh and omit lower LOD draws");
        var frame = StreamedSceneExporter.CreateFrame(placement);
        Check(frame.LocalPosition.X == -5 && frame.LocalPosition.Y == 6 && frame.LocalPosition.Z == 7 && frame.LocalScale.Z == 2,
            "FBX conversion mirrors Unity X and retains translation and scale");
        Reject(() => StreamedSceneChunk.Read(encoded.AsSpan(0, encoded.Length - 1)));
        fixture[496] = 3;
        Reject(() => StreamedSceneChunk.ReadDecoded(fixture));

        foreach (var (bucketed, count) in new[] { (false, 2u), (true, 2u), (true, 3u) })
        {
            using var lookup = new MemoryStream();
            using (var writer = new BinaryWriter(lookup, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(bucketed ? 8 + 24 * count : 16 + 16 * count); writer.Write(count);
                // Put a matching key in the bucket metadata to ensure it is skipped.
                writer.Write(bucketed ? 11ul : 0ul);
                if (bucketed)
                    for (int bucket = 1; bucket < count; bucket++) writer.Write(1_000_000ul);
                writer.Write(11ul); writer.Write(0u); writer.Write(1u);
                writer.Write(12ul); writer.Write(uint.MaxValue); writer.Write(0u);
                if (count == 3) { writer.Write(0ul); writer.Write(0ul); }
                byte[] path = Encoding.Unicode.GetBytes("Assets\\Fixture.fbx##Mesh\0");
                writer.Write(path.Length); writer.Write(path);
            }
            lookup.Position = lookup.Length;
            var paths = StreamedScenePaths.Resolve(lookup, [11, 13]);
            Check(paths.Count == 1 && paths[11] == "Assets/Fixture.fbx##Mesh", "Resolve only selected, relative string offsets");
            Reject(() => StreamedScenePaths.Resolve(lookup, [12]));
            if (bucketed && count == 2)
            {
                lookup.Position = 4;
                lookup.WriteByte(3);
                Reject(() => StreamedScenePaths.Resolve(lookup, [11]));
            }
        }
        Console.WriteLine("PASS: streamed ECS LOD0 slots, scene placement, legacy and bucketed hash lookup, and corrupt ranges");
    }

    internal static void ExportFbxFixture(string path)
    {
        var model = new FbxFixture();
        foreach (int uvCount in new[] { 1, 2, 4 })
        {
            var frame = new AnimeStudio.ImportedFrame { Name = $"UV{uvCount}Fixture",
                LocalRotation = new AnimeStudio.Quaternion(0, 0, 0, 1), LocalScale = AnimeStudio.Vector3.One };
            model.RootFrame.AddChild(frame);
            var mesh = new AnimeStudio.ImportedMesh { Path = frame.Path, VertexList = [], SubmeshList = [],
                hasUV = Enumerable.Repeat(true, uvCount).ToArray(), uvType = new int[uvCount] };
            mesh.hasColor = uvCount == 4;
            for (int i = 0; i < 4; i++)
                mesh.VertexList.Add(new AnimeStudio.ImportedVertex { Vertex = new AnimeStudio.Vector3(i % 2, i / 2, 0),
                    UV = Enumerable.Range(0, uvCount).Select(layer => new[] { (i % 2 + layer) / 4f, i / 2f }).ToArray(),
                    Color = new AnimeStudio.Color(i % 2, i / 2, 0, 1) });
            mesh.SubmeshList.Add(new AnimeStudio.ImportedSubmesh { Material = "First", FaceList = [new() { VertexIndices = [0, 1, 2] }] });
            mesh.SubmeshList.Add(new AnimeStudio.ImportedSubmesh { Material = "Second", FaceList = [new() { VertexIndices = [2, 1, 3] }] });
            model.MeshList.Add(mesh);
        }
        CharacterModelExporter.ExportFbx(path, model, skins: false);
    }

    private sealed class FbxFixture : AnimeStudio.IImported
    {
        public AnimeStudio.ImportedFrame RootFrame { get; } = new() { Name = "Fixture",
            LocalRotation = new AnimeStudio.Quaternion(0, 0, 0, 1), LocalScale = AnimeStudio.Vector3.One };
        public List<AnimeStudio.ImportedMesh> MeshList { get; } = [];
        public List<AnimeStudio.ImportedMaterial> MaterialList { get; } = [
            new() { Name = "First", Diffuse = new AnimeStudio.Color(1, 0, 0, 1), Textures = [] },
            new() { Name = "Second", Diffuse = new AnimeStudio.Color(0, 1, 0, 1), Textures = [] },
        ];
        public List<AnimeStudio.ImportedTexture> TextureList { get; } = [];
        public List<AnimeStudio.ImportedKeyframedAnimation> AnimationList { get; } = [];
        public List<AnimeStudio.ImportedMorph> MorphList { get; } = [];
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid scene fixture was accepted");
    }

    private static byte[] Chunk()
    {
        var b = new byte[800];
        void U16(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), value);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value);
        void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), value);
        void F32(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at), value);
        void Pointer(int at, int target) => U32(at, (uint)(target - at));
        void Table(int at, int vtable, ushort size, params ushort[] fields)
        {
            U32(at, (uint)(at - vtable)); U16(vtable, (ushort)(4 + fields.Length * 2)); U16(vtable + 2, size);
            for (int i = 0; i < fields.Length; i++) U16(vtable + 4 + i * 2, fields[i]);
        }
        Pointer(0, 24);
        Table(24, 4, 20, 0, 0, 0, 4, 0, 8, 12, 16);
        Pointer(28, 44); U32(44, 1); U32(48, 42);
        Pointer(32, 52); U32(52, 1); Pointer(56, 100);
        Pointer(36, 60); U32(60, 1); Pointer(64, 124);
        Pointer(40, 68); U32(68, 1); Pointer(72, 152);
        Table(100, 80, 8, 4); Pointer(104, 108); U32(108, 7); Encoding.UTF8.GetBytes("Fixture").CopyTo(b, 112);
        Table(124, 676, 8, 4); Pointer(128, 132); U32(132, 1); U32(136, 42);
        Table(152, 660, 12, 0, 0, 0, 4, 8); Pointer(156, 164); Pointer(160, 208);
        U32(164, 4);
        U16(168, 18); U16(170, 256);
        U16(176, 67); U16(178, 24);
        U16(184, 69); U16(186, 88);
        U16(192, 9); U16(194, 68);
        Table(208, 202, 8, 4); Pointer(212, 220); U32(220, 436);
        F32(224, 1); F32(244, 1); F32(264, 2); F32(272, 5); F32(276, 6); F32(280, 7); F32(284, 1);
        b[480] = 2; b[496] = 1;
        U32(504, 2); U64(512, 12); U64(520, 11); U64(552, 13); U64(560, 14);
        U32(592, 2); U16(598, 2); U16(622, 1);
        return b;
    }
}
