using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AS = AnimeStudio;
using CliProgram = AnimeStudio.Endfield.Cli.Program;

internal static class VfxExportRegression
{
    public static void Run()
    {
        string output = Path.Combine(Path.GetTempPath(), "endfield-vfx-regression-" + Guid.NewGuid().ToString("N"));
        const string path = "assets/effects/fixture.prefab";
        const long meshId = 9007199254740993; // Cannot round-trip through a JSON double.
        var manager = new AS.AssetsManager { Game = new AS.Game(AS.GameType.ArknightsEndfield, "VFX fixture") };
        var seed = FixtureFile(manager, "seed.assets", "staged-seed");
        var dependency = FixtureFile(manager, "mesh.assets", "staged-mesh");
        seed.m_Externals = [new AS.FileIdentifier { fileName = dependency.fileName, pathName = "archive:/mesh.assets" }];
        var bundle = Register(Uninitialized<AS.AssetBundle>(), seed, AS.ClassIDType.AssetBundle, 1);
        var root = Register(Uninitialized<AS.GameObject>(), seed, AS.ClassIDType.GameObject, 2);
        root.m_Name = "Fixture";
        root.m_IsActive = true;
        root.m_Components = [new AS.PPtr<AS.Component>(0, 3, seed)];
        var particle = Register(Uninitialized<AS.Object>(), seed, AS.ClassIDType.ParticleSystem, 3);
        var mesh = Register(Uninitialized<AS.Mesh>(), dependency, AS.ClassIDType.Mesh, meshId);
        mesh.m_Name = "Source particle mesh";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        mesh.m_Indices = [0, 1, 2];
        var subMesh = Uninitialized<AS.SubMesh>();
        subMesh.indexCount = 3;
        mesh.m_SubMeshes = [subMesh];
        var shader = Register(Uninitialized<AS.Shader>(), dependency, AS.ClassIDType.Shader, 5);
        shader.m_Name = "Fixture shader";
        var prop = Uninitialized<AS.SerializedProperty>();
        prop.m_Name = "_ZWrite"; prop.m_Type = AS.SerializedPropertyType.Float; prop.m_DefValue = [1];
        var props = Uninitialized<AS.SerializedProperties>(); props.m_Props = [prop];
        var state = Uninitialized<AS.SerializedShaderState>();
        state.zWrite = Uninitialized<AS.SerializedShaderFloatValue>(); state.zWrite.name = "_ZWrite";
        var pass = Uninitialized<AS.SerializedPass>(); pass.m_Name = "Forward"; pass.m_State = state;
        var sub = Uninitialized<AS.SerializedSubShader>(); sub.m_LOD = 600; sub.m_Passes = [pass];
        shader.m_ParsedForm = Uninitialized<AS.SerializedShader>();
        shader.m_ParsedForm.m_PropInfo = props; shader.m_ParsedForm.m_SubShaders = [sub];
        var material = Register(Uninitialized<AS.Material>(), seed, AS.ClassIDType.Material, 6);
        material.m_Name = "Fixture material"; material.m_Shader = new AS.PPtr<AS.Shader>(1, 5, seed);
        material.m_SavedProperties = Uninitialized<AS.UnityPropertySheet>();
        material.m_SavedProperties.m_Floats = [new("_ZWrite", 0)];
        material.m_SavedProperties.m_Colors = []; material.m_SavedProperties.m_TexEnvs = [];

        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        using var reader = new AS.EndianBinaryReader(bytes, AS.EndianType.LittleEndian, leaveOpen: true);
        writer.Write(0); writer.Write(2); writer.Write(0); writer.Write(2L); // Preload range and root pointer.
        long particleOffset = bytes.Position;
        writer.Write(1.25f);
        writer.Write(1); writer.Write(meshId); // External mesh reached through the particle TypeTree.
        writer.Write(0); writer.Write(4L); // A missing non-null object, unlike a null pointer.
        int particleSize = (int)(bytes.Position - particleOffset);
        long meshOffset = bytes.Position;
        writer.Write((byte)123);
        reader.Position = 0;
        var asset = new AS.AssetInfo(new AS.ObjectReader(reader, seed, Info(bundle, 0, (int)particleOffset), manager.Game));
        bundle.m_Container = [new(path, asset), new("assets/effects/unselected.prefab", asset)];
        bundle.m_PreloadTable = [new AS.PPtr<AS.Object>(0, 3, seed), new AS.PPtr<AS.Object>(0, 6, seed)];
        AS.TypeTreeNode Node(string type, string name, int level) => new(type, name, level, false);
        particle.serializedType = new AS.SerializedType { m_Type = new AS.TypeTree { m_Nodes =
        [
            Node("ParticleSystem", "Base", 0), Node("float", "lengthInSec", 1),
            Node("PPtr<Mesh>", "m_Mesh", 1), Node("int", "m_FileID", 2), Node("SInt64", "m_PathID", 2),
            Node("PPtr<Object>", "m_Missing", 1), Node("int", "m_FileID", 2), Node("SInt64", "m_PathID", 2),
        ] } };
        particle.reader = new AS.ObjectReader(reader, seed, Info(particle, particleOffset, particleSize), manager.Game);
        mesh.reader = new AS.ObjectReader(reader, dependency, Info(mesh, meshOffset, 1), manager.Game);
        particle.byteSize = (uint)particleSize;
        mesh.byteSize = 1;
        shader.reader = new AS.ObjectReader(reader, dependency, Info(shader, meshOffset, 1), manager.Game);
        material.reader = new AS.ObjectReader(reader, seed, Info(material, meshOffset, 1), manager.Game);
        shader.byteSize = material.byteSize = 1;
        var sources = new Dictionary<string, CliProgram.VfxBundleSource>
        {
            [seed.originalPath] = new("bundle/seed", ["Assets\\Effects\\Fixture.prefab"]),
            [dependency.originalPath] = new("bundle/mesh", []),
        };
        try
        {
            Check(CliProgram.ExportVfxAssets(manager, sources, new CliProgram.OriginalOutput(output), 16L * 1024 * 1024) == 0,
                "The selected prefab and available VFX inputs must be archived");
            using var index = ReadJson(output, "vfx-report.json");
            var report = index.RootElement;
            var selected = report.GetProperty("roots").EnumerateArray().Single();
            Check(selected.GetProperty("path").GetString() == path, "Selection must match normalized virtual paths only");
            var objects = report.GetProperty("objects").EnumerateArray().ToDictionary(row => row.GetProperty("Type").GetString()!);
            Check(objects.Count == 5 && objects["Mesh"].GetProperty("SourceBundle").GetString() == "bundle/mesh",
                "Dependencies reached by components must be archived once, with source provenance");
            using var materialJson = ReadJson(output, FileName(objects["Material"], "MetadataFile"));
            var materialDetails = materialJson.RootElement.GetProperty("details");
            var passState = materialDetails.GetProperty("scalar_pass_states").EnumerateArray().Single();
            var zWrite = passState.GetProperty("values").GetProperty("zWrite");
            Check(materialDetails.GetProperty("shader").GetProperty("Target").GetProperty("SerializedFile").GetString() == dependency.fileName &&
                passState.GetProperty("lod").GetInt32() == 600 && zWrite.GetProperty("Status").GetString() == "material_override" &&
                zWrite.GetProperty("Number").GetInt32() == 0, "Pass state must use the material's exact cross-file Shader reference and overrides");
            using var component = ReadJson(output, FileName(objects["ParticleSystem"], "MetadataFile"));
            var details = component.RootElement.GetProperty("details");
            var refs = details.GetProperty("references").EnumerateArray().ToDictionary(row => row.GetProperty("member").GetString()!);
            var meshRef = refs["m_Mesh"].GetProperty("reference");
            Check(details.GetProperty("tree").GetProperty("lengthInSec").GetSingle() == 1.25f &&
                meshRef.GetProperty("TargetArchived").GetBoolean() && meshRef.GetProperty("Target").GetProperty("PathId").GetString() == "9007199254740993",
                "Serializable settings and exact 64-bit cross-file identities must both survive");
            Check(report.GetProperty("unresolved_references").EnumerateArray().Single().GetProperty("Reference").GetProperty("PathId").GetString() == "4",
                "A missing non-null reference must be indexed without inventing a target");
            string obj = Path.Combine(output, FileName(objects["Mesh"], "PayloadFile"));
            Check(File.ReadLines(obj).Contains("f 3 2 1"), "The archived mesh must contain source triangles, not just a placeholder");
            string raw = Path.Combine(output, FileName(objects["ParticleSystem"], "RawFile"));
            Check(File.ReadAllBytes(raw).SequenceEqual(bytes.ToArray().Skip((int)particleOffset).Take(particleSize)),
                "Particle source bytes must be preserved exactly");
            Console.WriteLine("PASS: VFX path scoping, particle TypeTree, 64-bit cross-file mesh refs, unresolved refs, and exact raw sidecars");
        }
        finally { if (Directory.Exists(output)) Directory.Delete(output, recursive: true); }
    }

    private static AS.SerializedFile FixtureFile(AS.AssetsManager manager, string name, string source)
    {
        var file = Uninitialized<AS.SerializedFile>();
        file.assetsManager = manager;
        file.fileName = name;
        file.originalPath = source;
        file.unityVersion = "2022.3.0f1";
        file.version = [2022, 3, 0, 0];
        file.m_TargetPlatform = AS.BuildTarget.StandaloneWindows64;
        file.header = new AS.SerializedFileHeader { m_Version = AS.SerializedFileFormatVersion.LargeFilesSupport };
        file.Objects = [];
        file.ObjectsDic = [];
        file.m_Externals = [];
        file.m_RefTypes = [];
        manager.assetsFileList.Add(file);
        return file;
    }

    private static T Uninitialized<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static T Register<T>(T item, AS.SerializedFile file, AS.ClassIDType type, long id) where T : AS.Object
    {
        item.assetsFile = file;
        item.type = type;
        item.m_PathID = id;
        file.Objects.Add(item);
        file.ObjectsDic.Add(id, item);
        return item;
    }

    private static AS.ObjectInfo Info(AS.Object item, long start, int size) => new()
    {
        classID = (int)item.type, m_PathID = item.m_PathID, byteStart = start, byteSize = (uint)size, serializedType = item.serializedType,
    };
    private static JsonDocument ReadJson(string directory, string path) => JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, path)));
    private static string FileName(JsonElement row, string field) => row.GetProperty(field).GetString()!;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
