using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

// Diagnostic shader conversion is not a source-code or visual-reconstruction guarantee.
internal static class ShaderArchive
{
    internal sealed record Conversion(string? Text, string Status, string? Reason);

    internal static Conversion Convert(AS.Shader shader, long memoryBudget)
    {
        if (shader.m_ParsedForm is null && shader.m_Script is null)
            return new(null, "unavailable", "Shader serialized form was not parsed");
        if (shader.subShaderBlobs?.Any(blob => blob.m_HgPlatforms is not null) == true)
            return new(null, "unsupported", "HGSCLRU stream and range tables parsed; shader program reconstruction is not implemented");
        if (shader.platformInfos is not null)
            return new(null, "unsupported", "platformInfos shader format is not supported by the converter");
        if (shader.compressedBlob is null && shader.m_SubProgramBlob is null && shader.m_Script is null)
            return new(null, "unsupported", "No inline legacy program blob; streamed or unparsed shader data requires further decoding");
        if (shader.compressedBlob is not null && (shader.platforms is null || shader.offsets is null ||
            shader.compressedLengths is null || shader.decompressedLengths is null))
            return new(null, "unavailable", "Shader program tables are incomplete");
        long size = shader.decompressedSize;
        if (shader.decompressedLengths is not null)
            foreach (var row in shader.decompressedLengths)
                if (row is not null) foreach (uint length in row) size += length;
        // Conversion holds decoded segments and generated text in memory.
        if (size > Math.Min(memoryBudget / 4, 128L * 1024 * 1024))
            return new(null, "unsupported", "Shader program exceeds diagnostic conversion memory limit");
        try
        {
            string? text = AS.ShaderConverter.Convert(shader);
            return string.IsNullOrEmpty(text)
                ? new(null, "unsupported", "Converter returned no output")
                : new(text, "diagnostic", "Generated output may contain disassembly or errors and is not a valid source shader");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AS.AllocBudgetExceededException)
        {
            return new(null, "error", $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    // Do not embed binary payloads in JSON; retain the original object separately.
    internal static object Describe(AS.Shader shader, Conversion conversion) => new
    {
        name = shader.m_ParsedForm?.m_Name ?? shader.m_Name,
        parsed_form_available = shader.m_ParsedForm is not null,
        conversion_status = conversion.Status,
        conversion_reason = conversion.Reason,
        properties = shader.m_ParsedForm?.m_PropInfo?.m_Props,
        keywords = shader.m_ParsedForm?.m_KeywordNames,
        subshaders = shader.m_ParsedForm?.m_SubShaders?.Select(sub => new
        {
            lod = sub.m_LOD, tags = sub.m_Tags?.tags,
            passes = sub.m_Passes?.Select(pass => new { name = pass.m_Name, type = pass.m_Type.ToString(), pass.m_ProgramMask,
                serialized_state = pass.m_State,
                scalar_state_defaults = pass.m_State is { } state ? ShaderPassScalarState.Resolve(state, shader.m_ParsedForm.m_PropInfo?.m_Props) : null,
                vertex_variants = pass.progVertex?.m_SubPrograms?.Count, fragment_variants = pass.progFragment?.m_SubPrograms?.Count,
                vertex_player_variants = pass.progVertex?.m_PlayerSubPrograms?.Sum(group => group.Count),
                fragment_player_variants = pass.progFragment?.m_PlayerSubPrograms?.Sum(group => group.Count) }).ToArray(),
        }).ToArray(),
        platforms = shader.platforms?.Select(platform => platform.ToString()).ToArray(),
        compressed_blob_bytes = shader.compressedBlob?.Length,
        platform_info_count = shader.platformInfos?.Length,
        shader.m_EnableShaderLODStreaming,
        shader.m_ExternalBlobTailOffset,
        shader.m_ExternalBlobTailBytes,
        subshader_blobs = shader.subShaderBlobs?.Select(blob => new
        {
            lod = blob.m_ShaderLOD, compressed_bytes = blob.m_CompressedBlob?.Length,
            small_blob_hex = blob.m_CompressedBlob is { Length: <= 32 } ? System.Convert.ToHexString(blob.m_CompressedBlob) : null,
            resource = blob.m_HgStreamData, program_ranges = blob.m_HgPlatforms,
            offsets = blob.m_Offsets, compressed_lengths = blob.m_CompressedLengths, decompressed_lengths = blob.m_DecompressedLengths,
        }).ToArray(),
    };
}
