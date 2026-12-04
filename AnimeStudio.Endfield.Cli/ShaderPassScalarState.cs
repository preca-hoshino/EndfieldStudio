using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

// Resolve the scalar values needed by a future ShaderLab emitter. This is
// evidence only: the caller must still validate enum domains and pipeline state.
internal static class ShaderPassScalarState
{
    internal sealed record Value(string Status, string? Property, double? Number);

    internal static Dictionary<string, Value> Resolve(AS.SerializedShaderState state,
        IReadOnlyList<AS.SerializedProperty>? properties, AS.UnityPropertySheet? overrides = null)
    {
        var defaults = (properties ?? []).ToLookup(p => p.m_Name, StringComparer.Ordinal);
        var ints = (overrides?.m_Ints ?? []).ToLookup(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var floats = (overrides?.m_Floats ?? []).ToLookup(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var values = new Dictionary<string, Value>(StringComparer.Ordinal);
        void Add(string key, AS.SerializedShaderFloatValue? field)
        {
            if (field is null) return;
            if (string.IsNullOrEmpty(field.name))
            {
                values.Add(key, float.IsFinite(field.val) ? new("literal", null, field.val) : new("invalid_number", null, null));
                return;
            }
            string name = field.name;
            var candidates = defaults[name].Take(2).ToArray();
            Value result;
            if (candidates.Length != 1)
                result = new(candidates.Length == 0 ? "unknown_property" : "ambiguous_property", name, null);
            else if (candidates[0].m_Type is not (AS.SerializedPropertyType.Float or AS.SerializedPropertyType.Range or AS.SerializedPropertyType.Int))
                result = new("unsupported_property_type", name, null);
            else
            {
                var intsForName = ints[name].Take(2).ToArray();
                var floatsForName = floats[name].Take(2).ToArray();
                bool isInt = candidates[0].m_Type == AS.SerializedPropertyType.Int;
                if (intsForName.Length + floatsForName.Length > 1)
                    result = new("ambiguous_override", name, null);
                else if (isInt && floatsForName.Length != 0 || !isInt && intsForName.Length != 0)
                    result = new("override_type_mismatch", name, null);
                else if (intsForName.Length == 1)
                    result = new("material_override", name, intsForName[0]);
                else if (floatsForName.Length == 1)
                    result = Number("material_override", name, floatsForName[0], false);
                else
                    result = candidates[0].m_DefValue is { Length: > 0 } def
                        ? Number("shader_default", name, def[0], isInt) : new("missing_default", name, null);
            }
            values.Add(key, result);
        }

        Add("zClip", state.zClip); Add("zTest", state.zTest); Add("zWrite", state.zWrite);
        Add("culling", state.culling); Add("alphaToMask", state.alphaToMask);
        if (state.rtBlend is { Count: > 0 } targets)
            for (int i = 0; i < (state.rtSeparateBlend ? targets.Count : 1); i++)
            {
                var rt = targets[i];
                Add($"rt{i}.srcBlend", rt.srcBlend); Add($"rt{i}.destBlend", rt.destBlend);
                Add($"rt{i}.srcBlendAlpha", rt.srcBlendAlpha); Add($"rt{i}.destBlendAlpha", rt.destBlendAlpha);
                Add($"rt{i}.blendOp", rt.blendOp); Add($"rt{i}.blendOpAlpha", rt.blendOpAlpha);
                Add($"rt{i}.colMask", rt.colMask);
            }
        return values;
    }

    private static Value Number(string status, string name, float number, bool isInt) =>
        !float.IsFinite(number) || (isInt && (number != MathF.Truncate(number) || (double)number > int.MaxValue || number < int.MinValue))
            ? new("invalid_number", name, null) : new(status, name, number);
}
