// Copied into a temporary Unity project by validate_unity_shader.py.
// This checks only the default keyword configuration and selected graphics API.
using System;
using System.IO;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class EndfieldShaderValidation
{
    [Serializable] private sealed class Message
    {
        public string severity, platform, message;
        public int line;
    }
    [Serializable] private sealed class Report
    {
        public string shader, unity_version, graphics_device, error;
        public bool supported, pass_success, success;
        public int pass_count;
        public Message[] messages;
        public string[] bound_textures, submitted_constant_buffers;
        public string bound_shadow_texture;
        public TextureAudit[] texture_audits;
        public string expected_center_rgba, actual_center_rgba;
        public bool render_checked, render_success;
        public string draw_mode;
        public int mesh_triangles;
        public string expected_rt1_rgba, actual_rt1_rgba;
        public bool rt1_success;
        public TargetSummary rt0_summary, rt1_summary;
    }

    [Serializable] private sealed class TextureAudit
    {
        public string property, rgba8_bottom_first_sha256, graphics_format, filter, wrap_u, wrap_v;
        public int width, height, mip_count, anisotropy;
    }

    [Serializable] private sealed class TargetSummary
    {
        public int width, height, changed_pixels;
        public string clear_rgba;
        public bool reference_checked;
        public int reference_pixels_over_tolerance, reference_max_channel_error;
        // Inclusive bounds, in Unity's bottom-left pixel coordinates. -1 means no change.
        public int min_x = -1, min_y = -1, max_x = -1, max_y = -1;
    }

    private static bool HasInput(string name) => File.Exists(Path.Combine(Application.dataPath, "..", name));

    public static void Run()
    {
        string[] args = Environment.GetCommandLineArgs();
        string output = null, expectedPixel = null, textures = null, constants = null, expectedRt1 = null;
        string clearRt0 = null, clearRt1 = null, textureWraps = null, shadowName = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "-endfieldShaderReport") output = args[i + 1];
            if (args[i] == "-endfieldExpectedCenter") expectedPixel = args[i + 1];
            if (args[i] == "-endfieldBindTextures") textures = args[i + 1];
            if (args[i] == "-endfieldTextureWraps") textureWraps = args[i + 1];
            if (args[i] == "-endfieldShadowTexture") shadowName = args[i + 1];
            if (args[i] == "-endfieldBindBuffers") constants = args[i + 1];
            if (args[i] == "-endfieldExpectedRt1") expectedRt1 = args[i + 1];
            if (args[i] == "-endfieldClearRt0") clearRt0 = args[i + 1];
            if (args[i] == "-endfieldClearRt1") clearRt1 = args[i + 1];
        }
        bool drawMesh = Array.IndexOf(args, "-endfieldDrawMesh") >= 0;
        if (string.IsNullOrEmpty(output)) throw new ArgumentException("Missing -endfieldShaderReport");
        var report = new Report { shader = "Assets/Test.shader", messages = Array.Empty<Message>() };
        Material material = null;
        RenderTexture shadow = null;
        var buffers = new List<GraphicsBuffer>();
        try
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("No graphics device: compilation cannot be validated in -nographics mode");
            report.unity_version = Application.unityVersion;
            report.graphics_device = SystemInfo.graphicsDeviceType.ToString();
            Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(report.shader);
            if (shader == null) throw new InvalidOperationException("Unity did not import the shader");
            report.supported = shader.isSupported;
            material = new Material(shader);
            var names = textures?.Split(',') ?? Array.Empty<string>();
            var wraps = textureWraps?.Split(';');
            if (wraps != null && wraps.Length != names.Length)
                throw new ArgumentException("Texture wrap override count must match texture bindings");
            bool auditTextures = Array.IndexOf(args, "-endfieldAuditTextures") >= 0;
            bool rgba8Textures = Array.IndexOf(args, "-endfieldRgba8Textures") >= 0;
            if (auditTextures) report.texture_audits = new TextureAudit[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                var audit = BindTexture(material, shader, names[i], i, auditTextures, rgba8Textures, wraps?[i]);
                if (auditTextures) report.texture_audits[i] = audit;
            }
            report.bound_textures = names;
            if (shadowName != null)
            {
                int index = shader.FindPropertyIndex(shadowName);
                if (expectedPixel == null || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 ||
                    Array.IndexOf(names, shadowName) >= 0 || index < 0 || shader.GetPropertyType(index) != ShaderPropertyType.Texture ||
                    shader.GetPropertyTextureDimension(index) != TextureDimension.Tex2D)
                    throw new ArgumentException("Expected a distinct declared 2D shadow property for a D3D11 draw");
                var desc = new RenderTextureDescriptor(4, 4, RenderTextureFormat.Shadowmap, 24)
                { shadowSamplingMode = ShadowSamplingMode.CompareDepths };
                shadow = new RenderTexture(desc) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
                if (!shadow.Create() || shadow.descriptor.shadowSamplingMode != ShadowSamplingMode.CompareDepths)
                    throw new InvalidOperationException("Could not create comparison-depth fixture");
                var previous = RenderTexture.active;
                try
                {
                    RenderTexture.active = shadow;
                    GL.Clear(true, false, Color.black, 0.5f);
                }
                finally { RenderTexture.active = previous; }
                material.SetTexture(shadowName, shadow);
                report.bound_shadow_texture = shadowName;
            }
            var bufferNames = constants?.Split(',') ?? Array.Empty<string>();
            for (int i = 0; i < bufferNames.Length; i++) BindBuffer(material, bufferNames[i], i, buffers);
            report.submitted_constant_buffers = bufferNames;
            report.pass_count = material.passCount;
            report.pass_success = report.pass_count > 0;
            for (int i = 0; i < report.pass_count; i++)
                report.pass_success &= material.SetPass(i);
            if (expectedPixel != null && report.supported && report.pass_success)
                CheckCenterPixel(material, expectedPixel, report, drawMesh, expectedRt1, clearRt0, clearRt1);
            var messages = ShaderUtil.GetShaderMessages(shader);
            report.messages = Array.ConvertAll(messages, m => new Message
            {
                severity = m.severity.ToString(), platform = m.platform.ToString(), message = m.message, line = m.line,
            });
            report.success = report.supported && report.pass_success &&
                (expectedPixel == null || report.render_success) &&
                (expectedRt1 == null || report.rt1_success) &&
                !Array.Exists(report.messages, m => string.Equals(m.severity, "Error", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) { report.error = exception.ToString(); report.success = false; }
        finally
        {
            if (material != null) UnityEngine.Object.DestroyImmediate(material);
            if (shadow != null) UnityEngine.Object.DestroyImmediate(shadow);
            foreach (var buffer in buffers) buffer.Dispose();
            File.WriteAllText(output, JsonUtility.ToJson(report, true));
        }
        EditorApplication.Exit(report.success ? 0 : 1);
    }

    private struct RawRow { public uint x, y, z, w; }

    private static void BindBuffer(Material material, string name, int slot, List<GraphicsBuffer> buffers)
    {
        string path = Path.Combine(Application.dataPath, "..", "ProbeBuffers", $"{slot}.bin");
        using var reader = new BinaryReader(File.OpenRead(path));
        long bytes = reader.BaseStream.Length;
        if (bytes < 16 || bytes > 65536 || bytes % 16 != 0)
            throw new InvalidDataException("Expected complete 16-byte constant-buffer rows");
        var rows = new RawRow[(int)bytes / 16];
        for (int i = 0; i < rows.Length; i++)
            rows[i] = new RawRow { x = reader.ReadUInt32(), y = reader.ReadUInt32(), z = reader.ReadUInt32(), w = reader.ReadUInt32() };
        var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Constant, rows.Length, 16);
        buffers.Add(buffer);
        buffer.SetData(rows);
        // Unity does not expose named cbuffer reflection here. Only a draw
        // whose output depends on this data validates the requested name.
        material.SetConstantBuffer(Shader.PropertyToID(name), buffer, 0, (int)bytes);
    }

    private static TextureAudit BindTexture(Material material, Shader shader, string name, int slot, bool audit, bool rgba8, string wrap)
    {
        int index = shader.FindPropertyIndex(name);
        if (index < 0 || shader.GetPropertyType(index) != ShaderPropertyType.Texture ||
            shader.GetPropertyTextureDimension(index) != TextureDimension.Tex2D)
            throw new ArgumentException("Not a declared 2D texture property: " + name);
        string path = $"Assets/Inputs/{slot}.png";
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null) throw new InvalidOperationException("Cannot import texture: " + path);
        importer.sRGBTexture = false;
        importer.mipmapEnabled = false;
        importer.npotScale = TextureImporterNPOTScale.None;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        TextureWrapMode? requestedU = null, requestedV = null;
        if (wrap != null && wrap != "-")
        {
            var axes = wrap.Split(',');
            if (axes.Length != 2) throw new ArgumentException("Expected two texture wrap modes");
            importer.wrapModeU = (requestedU = ParseWrap(axes[0])).Value;
            importer.wrapModeV = (requestedV = ParseWrap(axes[1])).Value;
        }
        if (audit)
        {
            importer.GetSourceTextureWidthAndHeight(out int width, out int height);
            if (width > 2048 || height > 2048) throw new InvalidDataException("Texture audit is limited to 2048×2048 inputs");
            importer.isReadable = true;
        }
        if (rgba8)
        {
            var settings = importer.GetDefaultPlatformTextureSettings();
            settings.format = TextureImporterFormat.RGBA32;
            importer.SetPlatformTextureSettings(settings);
        }
        importer.SaveAndReimport();
        var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if (texture == null) throw new InvalidOperationException("Cannot load texture: " + path);
        if (rgba8 && texture.graphicsFormat != UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm)
            throw new InvalidDataException($"Expected linear RGBA8 for {name}; Unity imported {texture.graphicsFormat}");
        if (requestedU.HasValue && (texture.wrapModeU != requestedU.Value || texture.wrapModeV != requestedV.Value))
            throw new InvalidDataException($"Unity did not apply the requested U/V wrap for {name}");
        material.SetTexture(name, texture);
        if (!audit) return null;
        var pixels = texture.GetPixels32(0);
        var rgba = new byte[pixels.Length * 4];
        for (int i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i]; int offset = i * 4;
            rgba[offset] = c.r; rgba[offset + 1] = c.g; rgba[offset + 2] = c.b; rgba[offset + 3] = c.a;
        }
        using var hash = SHA256.Create();
        return new TextureAudit { property = name, width = texture.width, height = texture.height,
            mip_count = texture.mipmapCount, graphics_format = texture.graphicsFormat.ToString(),
            filter = texture.filterMode.ToString(), wrap_u = texture.wrapModeU.ToString(), wrap_v = texture.wrapModeV.ToString(),
            anisotropy = texture.anisoLevel, rgba8_bottom_first_sha256 = BitConverter.ToString(hash.ComputeHash(rgba)).Replace("-", "").ToLowerInvariant() };
    }

    private static TextureWrapMode ParseWrap(string mode) => mode switch
    {
        "repeat" => TextureWrapMode.Repeat,
        "clamp" => TextureWrapMode.Clamp,
        _ => throw new ArgumentException("Unsupported texture wrap mode: " + mode),
    };

    [Serializable] private sealed class MeshInput
    {
        public Vector3[] positions;
        public int[] triangles;
        public Vector4[] colors, uv0, uv1, uv4;
    }

    private static void LoadMesh(Mesh mesh)
    {
        string path = Path.Combine(Application.dataPath, "..", "ProbeMesh.json");
        var input = JsonUtility.FromJson<MeshInput>(File.ReadAllText(path));
        if (input?.positions == null || input.positions.Length < 3 || input.positions.Length > 65536 ||
            input.triangles == null || input.triangles.Length == 0 || input.triangles.Length > 196608 || input.triangles.Length % 3 != 0)
            throw new InvalidDataException("Expected bounded positions and triangle indices");
        int count = input.positions.Length;
        bool Finite(float n) => !float.IsNaN(n) && !float.IsInfinity(n);
        if (Array.Exists(input.positions, p => !Finite(p.x) || !Finite(p.y) || !Finite(p.z)) ||
            Array.Exists(input.triangles, i => (uint)i >= (uint)count))
            throw new InvalidDataException("Nonfinite position or out-of-range triangle index");
        void CheckChannel(Vector4[] values, string label)
        {
            if (values != null && (values.Length != count || Array.Exists(values,
                v => !Finite(v.x) || !Finite(v.y) || !Finite(v.z) || !Finite(v.w))))
                throw new InvalidDataException("Invalid mesh channel: " + label);
        }
        CheckChannel(input.colors, "colors"); CheckChannel(input.uv0, "uv0");
        CheckChannel(input.uv1, "uv1"); CheckChannel(input.uv4, "uv4");
        mesh.indexFormat = IndexFormat.UInt32;
        mesh.vertices = input.positions;
        mesh.triangles = input.triangles;
        if (input.colors != null) mesh.colors = Array.ConvertAll(input.colors, c => new Color(c.x, c.y, c.z, c.w));
        if (input.uv0 != null) mesh.SetUVs(0, input.uv0);
        if (input.uv1 != null) mesh.SetUVs(1, input.uv1);
        if (input.uv4 != null) mesh.SetUVs(4, input.uv4);
    }

    private static Color32 ClearColor(string requested, Color32 expected)
    {
        if (requested == null) return expected.r < 128 ? (Color32)Color.red : (Color32)Color.black;
        if (!ColorUtility.TryParseHtmlString("#" + requested, out Color color))
            throw new ArgumentException("Clear color must be RRGGBBAA");
        return color;
    }

    private static void CheckCenterPixel(Material material, string expected, Report report, bool drawMesh, string expectedRt1,
        string clearRt0, string clearRt1)
    {
        if (!ColorUtility.TryParseHtmlString("#" + expected, out Color color))
            throw new ArgumentException("Expected center pixel must be RRGGBBAA");
        Color32 target = color;
        Color32 target1 = default;
        if (expectedRt1 != null)
        {
            if (!drawMesh || SystemInfo.supportedRenderTargetCount < 2)
                throw new NotSupportedException("RT1 check requires mesh mode and two render targets");
            if (!ColorUtility.TryParseHtmlString("#" + expectedRt1, out Color color1))
                throw new ArgumentException("Expected RT1 pixel must be RRGGBBAA");
            target1 = color1;
            report.expected_rt1_rgba = expectedRt1;
        }
        report.expected_center_rgba = expected;
        var previous = RenderTexture.active;
        var rt = RenderTexture.GetTemporary(32, 32, drawMesh ? 24 : 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        RenderTexture rt1 = null;
        Texture2D pixel = null;
        Mesh mesh = null;
        try
        {
            RenderTexture.active = rt;
            // By default distinguish an untouched center from the expectation.
            // Reference comparisons can specify a fixed clear, even if their center is untouched.
            Color32 clear = ClearColor(clearRt0, target);
            Color32 clear1 = ClearColor(clearRt1, target1);
            GL.Clear(drawMesh, true, clear);
            if (drawMesh)
            {
                mesh = new Mesh();
                LoadMesh(mesh);
                using var commands = new CommandBuffer { name = "Endfield shader mesh probe" };
                if (expectedRt1 != null)
                {
                    rt1 = RenderTexture.GetTemporary(32, 32, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                    RenderTexture.active = rt1;
                    GL.Clear(false, true, clear1);
                    commands.SetRenderTarget(new RenderTargetIdentifier[] { rt, rt1 }, rt);
                }
                else commands.SetRenderTarget(rt);
                commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                commands.DrawMesh(mesh, Matrix4x4.identity, material, 0, 0);
                Graphics.ExecuteCommandBuffer(commands);
                report.draw_mode = "mesh";
                report.mesh_triangles = (int)mesh.GetIndexCount(0) / 3;
            }
            else
            {
                // Graphics.Blit sets _MainTex from its source argument. Preserve
                // an explicitly bound _MainTex instead of replacing it with white.
                var source = report.bound_shadow_texture == "_MainTex" || Array.IndexOf(report.bound_textures, "_MainTex") >= 0
                    ? material.GetTexture("_MainTex") : Texture2D.whiteTexture;
                Graphics.Blit(source, rt, material, 0);
                report.draw_mode = "blit";
            }
            pixel = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, true);
            report.render_success = ReadTarget(rt, pixel, target, clear, 0, out report.actual_center_rgba, out report.rt0_summary);
            if (rt1 != null)
                report.rt1_success = ReadTarget(rt1, pixel, target1, clear1, 1, out report.actual_rt1_rgba, out report.rt1_summary);
            report.render_checked = true;
        }
        finally
        {
            RenderTexture.active = previous;
            if (rt1 != null) RenderTexture.ReleaseTemporary(rt1);
            RenderTexture.ReleaseTemporary(rt);
            if (pixel != null) UnityEngine.Object.DestroyImmediate(pixel);
            if (mesh != null) UnityEngine.Object.DestroyImmediate(mesh);
        }
    }

    private static string Rgba(Color32 c) => $"{c.r:X2}{c.g:X2}{c.b:X2}{c.a:X2}";

    private static bool ReadTarget(RenderTexture rt, Texture2D pixel, Color32 target, Color32 clear, int index,
        out string rgba, out TargetSummary summary)
    {
        RenderTexture.active = rt;
        pixel.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
        var pixels = pixel.GetPixels32();
        int width = rt.width, height = rt.height;
        Color32 actual = pixels[(height / 2) * width + width / 2];
        rgba = Rgba(actual);
        summary = new TargetSummary { width = width, height = height, clear_rgba = Rgba(clear) };
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var c = pixels[y * width + x];
            if (c.r == clear.r && c.g == clear.g && c.b == clear.b && c.a == clear.a) continue;
            if (summary.changed_pixels++ == 0)
            {
                summary.min_x = summary.max_x = x;
                summary.min_y = summary.max_y = y;
            }
            else
            {
                summary.min_x = Math.Min(summary.min_x, x);
                summary.max_x = Math.Max(summary.max_x, x);
                summary.min_y = Math.Min(summary.min_y, y);
                summary.max_y = Math.Max(summary.max_y, y);
            }
        }
        if (HasInput($"CaptureRt{index}")) File.WriteAllBytes($"CaptureRt{index}.png", pixel.EncodeToPNG());
        string reference = $"ReferenceRt{index}.png";
        if (HasInput(reference))
        {
            var expected = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                if (!expected.LoadImage(File.ReadAllBytes(reference)) || expected.width != width || expected.height != height)
                    throw new InvalidDataException($"RT{index} reference must be a {width}x{height} PNG");
                var baseline = expected.GetPixels32();
                summary.reference_checked = true;
                for (int i = 0; i < pixels.Length; i++)
                {
                    int error = ChannelError(pixels[i], baseline[i]);
                    if (error > 2) summary.reference_pixels_over_tolerance++;
                    summary.reference_max_channel_error = Math.Max(summary.reference_max_channel_error, error);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(expected); }
        }
        return ChannelError(actual, target) <= 2 && summary.reference_pixels_over_tolerance == 0;
    }

    private static int ChannelError(Color32 a, Color32 b)
    {
        return Math.Max(Math.Max(Math.Abs(a.r - b.r), Math.Abs(a.g - b.g)),
            Math.Max(Math.Abs(a.b - b.b), Math.Abs(a.a - b.a)));
    }
}
