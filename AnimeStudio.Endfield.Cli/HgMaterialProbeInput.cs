using System.Globalization;
using System.Text.Json;

namespace AnimeStudio.Endfield.Cli;

// An explicitly selected VFX archive sidecar, not a runtime material lookup.
internal sealed record HgMaterialProbeInput(string SerializedFile, string PathId, string Name,
    Dictionary<string, ShaderPassScalarState.Value> State, IReadOnlyDictionary<string, float[]> BufferValues)
{
    private static Dictionary<string, float[]> ReadBufferValues(JsonElement details)
    {
        var values = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? name, float[] value)
        {
            if (string.IsNullOrEmpty(name)) throw new InvalidDataException("Missing saved material property name");
            if (!values.TryAdd(name, value)) duplicates.Add(name);
        }
        foreach (string kind in new[] { "floats", "colors", "textures" })
        {
            if (!details.TryGetProperty(kind, out var list)) continue;
            foreach (var row in list.EnumerateArray())
            {
                switch (kind)
                {
                    case "floats": Add(row.GetProperty("name").GetString(), [row.GetProperty("value").GetSingle()]); break;
                    case "colors": Add(row.GetProperty("name").GetString(), row.GetProperty("value").EnumerateArray().Select(v => v.GetSingle()).ToArray()); break;
                    case "textures":
                        string? slot = row.GetProperty("slot").GetString();
                        if (string.IsNullOrEmpty(slot)) throw new InvalidDataException("Missing texture slot name");
                        var scale = row.GetProperty("scale"); var offset = row.GetProperty("offset");
                        Add(slot + "_ST", [scale.GetProperty("X").GetSingle(), scale.GetProperty("Y").GetSingle(),
                            offset.GetProperty("X").GetSingle(), offset.GetProperty("Y").GetSingle()]);
                        break;
                }
            }
        }
        foreach (string name in duplicates) values.Remove(name);
        return values;
    }

    internal static HgMaterialProbeInput Read(string path, string shaderFile, long shaderId,
        HgShaderProgram.Program program, IReadOnlyList<HgShaderIndex.Variant> references)
    {
        var passes = references.Select(r => (r.SubShader, r.Lod, r.Pass)).Distinct().Take(2).ToArray();
        if (passes.Length != 1) throw new InvalidDataException("Material compile probe requires one referenced shader pass");
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("Material sidecar exceeds 4 MiB");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != "Material") throw new InvalidDataException("Expected VFX Material metadata");
            var details = root.GetProperty("details");
            var target = details.GetProperty("shader").GetProperty("Target");
            if (target.ValueKind != JsonValueKind.Object || target.GetProperty("SerializedFile").GetString() != shaderFile ||
                target.GetProperty("PathId").GetString() != shaderId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("Material sidecar does not reference the selected shader identity");
            var keywords = program.Keywords.ToHashSet(StringComparer.Ordinal);
            if (details.GetProperty("m_ValidKeywords").EnumerateArray().Any(k => k.GetString() is not { } name || !keywords.Contains(name)))
                throw new InvalidDataException("Selected program does not contain every valid material keyword");
            var (sub, lod, pass) = passes[0];
            var rows = details.GetProperty("scalar_pass_states").EnumerateArray().Where(row =>
                row.GetProperty("subshader").GetInt32() == sub && row.GetProperty("lod").GetInt32() == lod &&
                row.GetProperty("pass").GetInt32() == pass).Take(2).ToArray();
            if (rows.Length != 1) throw new InvalidDataException("Expected exactly one matching material pass state");
            var state = rows[0].GetProperty("values").Deserialize<Dictionary<string, ShaderPassScalarState.Value>>()
                ?? throw new InvalidDataException("Matching material pass has no values");
            var id = root.GetProperty("id");
            return new(id.GetProperty("SerializedFile").GetString() ?? throw new InvalidDataException("Missing material file identity"),
                id.GetProperty("PathId").GetString() ?? throw new InvalidDataException("Missing material path ID"),
                root.GetProperty("name").GetString() ?? "", state, ReadBufferValues(details));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Malformed VFX material sidecar", e);
        }
    }
}
