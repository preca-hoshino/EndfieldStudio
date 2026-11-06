using System.Collections.Specialized;
using System.Text;
using AnimeStudio;

internal static class ManagedReferenceRegression
{
    public static void Run()
    {
        TypeTreeNode N(string type, string name, int level, bool align = false) => new(type, name, level, align);
        var registry = new[]
        {
            N("ManagedReferencesRegistry", "references", 1), N("int", "version", 2), N("vector", "RefIds", 2),
            N("Array", "Array", 3, true), N("int", "size", 4), N("ReferencedObject", "data", 4),
            N("SInt64", "rid", 5), N("ReferencedManagedType", "type", 5), N("string", "class", 6),
            N("string", "ns", 6), N("string", "asm", 6), N("ReferencedObjectData", "data", 5)
        };
        var root = new TypeTree { m_Nodes = [N("Fixture", "Base", 0), N("string", "name", 1), .. registry] };
        var driver = new SerializedType
        {
            m_KlassName = "Driver", m_NameSpace = "Tests", m_AsmName = "OriginalFixtures",
            m_Type = new() { m_Nodes = [N("Driver", "Base", 0), N("int", "id", 1),
                N("managedReference", "target", 1), N("SInt64", "rid", 2), .. registry] }
        };
        var pose = new SerializedType
        {
            m_KlassName = "Pose", m_NameSpace = "Tests", m_AsmName = "OriginalFixtures",
            m_Type = new() { m_Nodes = [N("Pose", "Base", 0), N("float", "weight", 1), N("string", "label", 1)] }
        };
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        void Align() { while (stream.Position % 4 != 0) writer.Write((byte)0); }
        void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length); writer.Write(bytes); Align(); }
        void Identity(long id, string type) { writer.Write(id); Text(type); Text(type.Length == 0 ? "" : "Tests"); Text(type.Length == 0 ? "" : "OriginalFixtures"); }
        Text("Original fixture");
        long versionOffset = stream.Position;
        writer.Write(2);
        long countOffset = stream.Position;
        writer.Write(3);
        Identity(7, "Driver"); writer.Write(19); writer.Write(8L); // Nested reference uses the containing registry.
        long secondIdOffset = stream.Position;
        Identity(8, "Pose"); writer.Write(0.75f); Text("Smile");
        Identity(-2, ""); // Unity's null managed-reference sentinel has no payload.
        Align();
        byte[] bytes = stream.ToArray();
        var decoded = ManagedReferenceTypeTreeReader.Read(bytes, root, [driver, pose]);
        var references = (OrderedDictionary)decoded["references"]!;
        var entries = (object[])references["RefIds"]!;
        var driverData = (OrderedDictionary)((OrderedDictionary)entries[0])["data"]!;
        var poseData = (OrderedDictionary)((OrderedDictionary)entries[1])["data"]!;
        Check(entries.Length == 3 && (int)driverData["id"]! == 19 && (long)((OrderedDictionary)driverData["target"]!)["rid"]! == 8,
            "Managed payloads must resolve their actual dynamic schema and keep nested reference IDs");
        Check(!driverData.Contains("references") && (float)poseData["weight"]! == 0.75f && (string)poseData["label"]! == "Smile",
            "Synthetic per-type registry nodes must not consume bytes belonging to the next managed payload");
        Check(((OrderedDictionary)entries[2])["data"] == null, "Null managed references must not consume a payload");
        Reject(bytes[..^1], root, [driver, pose], "Truncated payload/alignment must fail");
        Reject(bytes, root, [pose], "Missing dynamic schemas must fail instead of misaligning the following data");
        var invalidUtf8 = (byte[])bytes.Clone();
        invalidUtf8[4] = 0xff;
        Reject(invalidUtf8, root, [driver, pose], "Malformed UTF-8 identities must fail explicitly");
        var invalidCount = (byte[])bytes.Clone();
        BitConverter.GetBytes(int.MaxValue).CopyTo(invalidCount, countOffset);
        Reject(invalidCount, root, [driver, pose], "Unbounded managed-reference arrays must fail before allocation");
        var duplicate = (byte[])bytes.Clone();
        BitConverter.GetBytes(7L).CopyTo(duplicate, secondIdOffset);
        Reject(duplicate, root, [driver, pose], "Duplicate managed reference IDs must fail");
        var unknownVersion = (byte[])bytes.Clone();
        BitConverter.GetBytes(3).CopyTo(unknownVersion, versionOffset);
        Reject(unknownVersion, root, [driver, pose], "Unsupported registry versions must fail explicitly");
        Console.WriteLine("PASS: original managed-reference payloads, nested global references, nulls, bounds, truncation, duplicate IDs and missing schemas");
    }

    private static void Reject(byte[] bytes, TypeTree tree, SerializedType[] types, string message)
    {
        try { ManagedReferenceTypeTreeReader.Read(bytes, tree, types); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
