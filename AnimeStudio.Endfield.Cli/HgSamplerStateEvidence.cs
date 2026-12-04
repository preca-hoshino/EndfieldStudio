namespace AnimeStudio.Endfield.Cli;

// Exact observations from the VFXBaseV2 descriptor table. Do not generalize
// unverified bit fields or use these labels to choose a ShaderLab sampler.
internal static class HgSamplerStateEvidence
{
    internal static string Classify(string set, string name, uint word) => (set, name, word) switch
    {
        ("PerMaterial", _, 0x0001ffff) => "per_material_sentinel",
        ("Global", "s_point_repeat_sampler", 0x00010000) or
        ("Global", "s_linear_repeat_sampler", 0x00010001) or
        ("Global", "s_trilinear_repeat_sampler", 0x00010002) or
        ("Global", "s_point_clamp_sampler" or "s_point_clamp_float_sampler", 0x00010054) or
        ("Global", "s_linear_clamp_sampler", 0x00010055) or
        ("Global", "s_trilinear_clamp_sampler", 0x00010056) or
        ("Global", "s_linear_repeat_compare_sampler", 0x00010101) or
        ("Global", "s_linear_clamp_compare_sampler", 0x00010155) or
        ("Global", "mirror_linear_sampler_SceneColorTexture", 0x000100a9) => "observed_named_global_pattern",
        _ => "unclassified",
    };
}
