using System.Globalization;
using System.Text.RegularExpressions;

namespace AnimeStudio.Endfield.Cli;

// Stage-local names for explicitly supplied diagnostic bytes, not original game bindings.
internal static partial class HgProbeConstantBuffers
{
    internal sealed record Slot(string Stage, int Register, uint Rows, string Name);

    internal static Slot[] Describe(HgShaderProgram.Program program) => program.Stages
        .Where(s => s.StageName is "vertex" or "fragment")
        .SelectMany(s => (s.DxbcBindings?.Bindings ?? []).Where(b => b.Kind == "b" && b.ConstantBufferRows.HasValue)
            .Select(b => new Slot(s.StageName!, b.Register, b.ConstantBufferRows!.Value,
                FormattableString.Invariant($"EndfieldProbe_{s.StageName}_b{b.Register}"))))
        .ToArray();

    internal sealed record Access(Slot Slot, int[] StaticByteOffsets, bool HasUnclassifiedAccess);

    internal static string Rename(string source, IReadOnlyList<Slot> slots) => Rename(source, slots, out _);

    internal static string Rename(string source, IReadOnlyList<Slot> slots, out Access[] accesses)
    {
        if (source.Length > 2 * 1024 * 1024) throw new InvalidDataException("Stage text exceeds diagnostic budget");
        string code = Comment().Replace(source, m => new string(' ', m.Length));
        var declarations = Declaration().Matches(code).ToLookup(m => m.Groups["register"].Value, StringComparer.Ordinal);
        if (declarations.Sum(g => g.Count()) != slots.Count || CbufferToken().Matches(code).Count != slots.Count)
            throw new InvalidDataException("Native HLSL constant-buffer declarations differ from DXBC inventory");
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        var identifiers = Identifier().Matches(code);
        var occupied = identifiers.Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            string index = slot.Register.ToString(CultureInfo.InvariantCulture);
            var matches = declarations[index].Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Groups["buffer"].Value != "cb" + index ||
                matches[0].Groups["field"].Value != "cb" + index ||
                !uint.TryParse(matches[0].Groups["rows"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint rows) ||
                rows != slot.Rows || rows is 0 or > 4096 || !occupied.Add(slot.Name) || !occupied.Add(slot.Name + "_rows") ||
                !replacements.TryAdd("cb" + index, slot.Name))
                throw new InvalidDataException($"Unsupported native HLSL constant buffer for {slot.Stage} b{index}");
        }
        var names = declarations.SelectMany(g => g).Select(m => m.Groups["buffer"].Index).ToHashSet();
        var members = declarations.SelectMany(g => g).Select(m => m.Groups["field"].Index).ToHashSet();
        var uses = identifiers.ToLookup(m => m.Value, StringComparer.Ordinal);
        accesses = slots.Select(slot =>
        {
            var offsets = new SortedSet<int>();
            bool unclassified = false;
            foreach (var use in uses[FormattableString.Invariant($"cb{slot.Register}")])
            {
                if (names.Contains(use.Index) || members.Contains(use.Index)) continue;
                var read = StaticRead().Match(code, use.Index + use.Length);
                if (!read.Success || read.Index != use.Index + use.Length ||
                    !int.TryParse(read.Groups["row"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int row) || row >= slot.Rows)
                {
                    unclassified = true;
                    continue;
                }
                string mask = read.Groups["mask"].Success ? read.Groups["mask"].Value : "xyzw";
                foreach (char c in mask) offsets.Add(row * 16 + "xyzw".IndexOf(c) * 4);
            }
            return new Access(slot, offsets.ToArray(), unclassified);
        }).ToArray();
        var output = new System.Text.StringBuilder(source);
        foreach (var match in identifiers.Cast<Match>().Reverse())
            if (replacements.TryGetValue(match.Value, out string? name))
                output.Remove(match.Index, match.Length).Insert(match.Index, names.Contains(match.Index) ? name : name + "_rows");
        return output.ToString();
    }

    [GeneratedRegex(@"//[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.NonBacktracking)] private static partial Regex Comment();
    [GeneratedRegex(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.NonBacktracking)] private static partial Regex Identifier();
    [GeneratedRegex(@"\bcbuffer\b", RegexOptions.NonBacktracking)] private static partial Regex CbufferToken();
    [GeneratedRegex(@"\G\s*\[\s*(?<row>[0-9]+)\s*\](?:\s*\.\s*(?<mask>[xyzw]{1,4})\b)?")]
    private static partial Regex StaticRead();
    [GeneratedRegex(@"\bcbuffer\s+(?<buffer>cb[0-9]+)\s*:\s*register\s*\(\s*b(?<register>[0-9]+)\s*\)\s*\{\s*float4\s+(?<field>cb[0-9]+)\s*\[\s*(?<rows>[0-9]+)\s*\]\s*;\s*\}", RegexOptions.NonBacktracking)]
    private static partial Regex Declaration();
}
