using System.Runtime.CompilerServices;
using System.Text.Json;
using AnimeStudio;
using AnimeStudio.Endfield.Cli;
using UnityObject = AnimeStudio.Object;

internal static class CharacterModelScopeRegression
{
    public static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "endfield-model-scope-" + Guid.NewGuid().ToString("N"));
        string mainSource = Path.Combine(directory, "main.bundle"), npcSource = Path.Combine(directory, "npc.bundle");
        var manager = new AssetsManager { Game = new Game(GameType.ArknightsEndfield, "Synthetic scope regression") };
        AddHierarchy(manager, "main-serialized", mainSource, active: false);
        AddHierarchy(manager, "npc-serialized", npcSource, active: true);
        try
        {
            // The fixtures deliberately contain renderers with no MeshFilter.
            // Export discovers real processed hierarchies and writes visibility
            // metadata, but needs neither native FBX nor game asset decoding.
            var unscoped = CharacterModelExporter.Export(manager, Path.Combine(directory, "unscoped"),
                "^sharedcharacter$", includeAnimations: false);
            Check(unscoped.Models.Count == 2, "Equal root names from different source bundles must remain distinct before source scoping");
            string alias = Path.Combine(directory, "unused", "..", "main.bundle");
            if (OperatingSystem.IsWindows()) alias = alias.ToUpperInvariant();
            string scopedDirectory = Path.Combine(directory, "scoped");
            var scoped = CharacterModelExporter.Export(manager, scopedDirectory, "^SharedCharacter$",
                includeAnimations: false, rootSourceFiles: new HashSet<string> { alias });
            Check(scoped.Models.Count == 1 && scoped.Models[0].OriginalPath == mainSource &&
                  scoped.Models[0].SerializedFile == "main-serialized",
                "Source scoping must normalize full paths, use Windows case rules, and preserve original provenance");
            Check(scoped.RootSourceFiles?.Single() == Path.GetFullPath(alias), "Scope reports must record the normalized source selection");
            using (var json = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(scopedDirectory, scoped.Models[0].RendererMetadataFile!))))
            {
                var renderer = json.RootElement.EnumerateArray().Single();
                Check(renderer.GetProperty("hierarchy_path").GetString() == "SharedCharacter/Face_lod0" &&
                      renderer.GetProperty("local_active").GetBoolean() && !renderer.GetProperty("effective_active").GetBoolean() &&
                      renderer.GetProperty("renderer_enabled").GetBoolean() && !renderer.GetProperty("effective_visible").GetBoolean(),
                    "Renderer metadata must preserve child activity while applying inactive ancestor visibility");
                Check(renderer.GetProperty("lod_annotation").GetProperty("inferred_level").GetInt32() == 0 &&
                      !renderer.GetProperty("lod_annotation").GetProperty("authoritative").GetBoolean(),
                    "LOD names must remain a non-authoritative annotation");
            }
            var empty = CharacterModelExporter.Export(manager, Path.Combine(directory, "empty"),
                includeAnimations: false, rootSourceFiles: new HashSet<string>());
            Check(empty.Models.Count == 0 && !empty.Success, "An explicitly empty source selection cannot fall back to all loaded roots");
            var mismatchedName = CharacterModelExporter.Export(manager, Path.Combine(directory, "name-mismatch"), "^AnotherCharacter$",
                includeAnimations: false, rootSourceFiles: new HashSet<string> { mainSource });
            Check(mismatchedName.Models.Count == 0, "Root source scope and name regex must both match");
            Console.WriteLine("PASS: duplicate-root source scoping, path normalization, provenance, empty selection, and source visibility metadata");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static void AddHierarchy(AssetsManager manager, string name, string source, bool active)
    {
        var file = New<SerializedFile>();
        file.assetsManager = manager;
        file.fileName = name;
        file.fullName = name;
        file.originalPath = source;
        file.Objects = [];
        file.ObjectsDic = [];
        file.m_Externals = [];
        manager.assetsFileList.Add(file);
        T Register<T>(long id, ClassIDType type) where T : UnityObject
        {
            var item = New<T>();
            item.assetsFile = file;
            item.m_PathID = id;
            item.type = type;
            item.version = [2022, 3, 0, 0];
            file.Objects.Add(item);
            file.ObjectsDic.Add(id, item);
            return item;
        }
        var root = Register<GameObject>(1, ClassIDType.GameObject);
        root.m_Name = "SharedCharacter";
        root.m_IsActive = active;
        root.m_Components = [];
        var rootTransform = Register<Transform>(2, ClassIDType.Transform);
        root.m_Transform = rootTransform;
        rootTransform.m_GameObject = new PPtr<GameObject>(0, root.m_PathID, file);
        rootTransform.m_Father = new PPtr<Transform>(0, 0, file);
        rootTransform.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        rootTransform.m_LocalScale = new Vector3(1, 1, 1);
        var child = Register<GameObject>(3, ClassIDType.GameObject);
        child.m_Name = "Face_lod0";
        child.m_IsActive = true;
        child.m_Components = [];
        var childTransform = Register<Transform>(4, ClassIDType.Transform);
        child.m_Transform = childTransform;
        childTransform.m_GameObject = new PPtr<GameObject>(0, child.m_PathID, file);
        childTransform.m_Father = new PPtr<Transform>(0, rootTransform.m_PathID, file);
        childTransform.m_Children = [];
        childTransform.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        childTransform.m_LocalScale = new Vector3(1, 1, 1);
        rootTransform.m_Children = [new PPtr<Transform>(0, childTransform.m_PathID, file)];
        var renderer = Register<MeshRenderer>(5, ClassIDType.MeshRenderer);
        renderer.m_GameObject = new PPtr<GameObject>(0, child.m_PathID, file);
        renderer.m_Enabled = true;
        renderer.m_Materials = [];
        child.m_MeshRenderer = renderer;
    }

    private static T New<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
