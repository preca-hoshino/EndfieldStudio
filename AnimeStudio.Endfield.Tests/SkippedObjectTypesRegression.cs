using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AnimeStudio;
using UnityObject = AnimeStudio.Object;

internal static class SkippedObjectTypesRegression
{
    public static void Run()
    {
        var manager = NewManager();
        Check(manager.SkippedObjectTypes.Count == 0, "Object parsing must remain enabled by default");
        bool controllerCanParse = ClassIDType.AnimatorController.CanParse();
        bool overrideCanParse = ClassIDType.AnimatorOverrideController.CanParse();
        manager.SkippedObjectTypes.Add(ClassIDType.AnimatorController);
        manager.SkippedObjectTypes.Add(ClassIDType.AnimatorOverrideController);
        using var reader = Fixture(manager, out var file);
        ReadAssets(manager);
        Check(file.Objects.Count == 3, "Skipped unsupported objects and supported text must all remain indexed");
        foreach (var info in file.m_Objects.Take(2))
        {
            var retained = file.ObjectsDic[info.m_PathID];
            Check(retained.GetType() == typeof(UnityObject) && retained.type == (ClassIDType)info.classID &&
                  retained.m_PathID == info.m_PathID && retained.assetsFile == file && retained.reader.assetsFile == file &&
                  retained.byteSize == info.byteSize && retained.serializedType == info.serializedType,
                "Skipped constructors must preserve class, path, source, reader, size, and serialized-type metadata");
            Check(retained.GetRawData().Length == 0, "Skipped truncated controller data must remain available without decoding");
        }
        CheckText(file);
        Check(ClassIDType.AnimatorController.CanParse() == controllerCanParse &&
              ClassIDType.AnimatorOverrideController.CanParse() == overrideCanParse,
            "A manager parsing policy must not modify global TypeFlags");

        var normal = NewManager();
        Check(normal.SkippedObjectTypes.Count == 0 && !ReferenceEquals(normal.SkippedObjectTypes, manager.SkippedObjectTypes),
            "A new manager must not inherit another manager's skipped types or collection");
        using var normalReader = Fixture(normal, out var normalFile);
        ReadAssets(normal);
        Check(!normalFile.ObjectsDic.ContainsKey(101) && !normalFile.ObjectsDic.ContainsKey(102),
            "Without an explicit skip, truncated controllers must still use their ordinary constructors and fail to parse");
        CheckText(normalFile);
        Check(normalFile.Objects.Count == 1, "Normal supported objects must continue to parse after unsupported-object errors");
        Console.WriteLine("PASS: per-manager skipped object constructors, retained identity, normal TextAsset parsing, and independent defaults");
    }

    private static AssetsManager NewManager() => new()
    {
        Game = new Game(GameType.ArknightsEndfield, "Original synthetic object parsing fixture"),
    };

    private static FileReader Fixture(AssetsManager manager, out SerializedFile file)
    {
        // Original synthetic bytes only. Controllers start at physical EOF so
        // their ordinary named-object constructors fail immediately, before any
        // format-specific counts could allocate. The valid TextAsset is earlier.
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(new byte[16]);
            byte[] name = Encoding.UTF8.GetBytes("synthetic-text");
            writer.Write(name.Length);
            writer.Write(name);
            while (data.Position % 4 != 0) writer.Write((byte)0);
            byte[] script = Encoding.UTF8.GetBytes("original synthetic text payload");
            writer.Write(script.Length);
            writer.Write(script);
        }
        byte[] payload = data.ToArray();
        var reader = new FileReader("skipped-object-types.assets", new MemoryStream(new byte[512]));
        reader.BaseStream.Position = 0;
        reader.BaseStream.Write(payload);
        reader.BaseStream.SetLength(payload.Length);
        reader.Endian = EndianType.LittleEndian;
        file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.assetsManager = manager;
        file.reader = reader;
        file.game = manager.Game;
        file.fileName = "original-synthetic-objects";
        file.version = [2022, 3, 0, 0];
        file.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        file.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        file.Objects = [];
        file.ObjectsDic = [];
        file.m_Objects =
        [
            Info(101, ClassIDType.AnimatorController, payload.Length, 0),
            Info(102, ClassIDType.AnimatorOverrideController, payload.Length, 0),
            Info(103, ClassIDType.TextAsset, 16, checked((uint)payload.Length - 16)),
        ];
        manager.assetsFileList.Add(file);
        return reader;
    }

    private static ObjectInfo Info(long path, ClassIDType type, long start, uint size) => new()
    {
        m_PathID = path, classID = (int)type, byteStart = start, byteSize = size, serializedType = new SerializedType(),
    };

    private static void ReadAssets(AssetsManager manager) =>
        typeof(AssetsManager).GetMethod("ReadAssets", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, null);

    private static void CheckText(SerializedFile file)
    {
        Check(file.ObjectsDic[103] is TextAsset text && text.Name == "synthetic-text" &&
              Encoding.UTF8.GetString(text.m_Script) == "original synthetic text payload",
            "Allowed named TextAsset objects must retain normal name and payload decoding");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
