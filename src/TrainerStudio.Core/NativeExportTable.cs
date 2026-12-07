namespace TrainerStudio.Core;

/// <summary>A PE export in readable data. MaxScalarBytes bounds access to the containing section and the next export.</summary>
public sealed record NativeDataExport(string Name, uint Rva, string Section, bool Writable, int MaxScalarBytes);

/// <summary>The parts of a PE snapshot needed to index its data exports.</summary>
public sealed record NativeExportTable(string Module, uint ImageSize, NativeExportTable.Section[] Sections, NativeExportTable.Symbol[] Exports)
{
    public sealed record Section(string Name, uint Rva, uint VirtualSize, uint RawSize, bool Readable, bool Writable, bool Executable)
    {
        internal ulong End => (ulong)Rva + (VirtualSize == 0 ? RawSize : VirtualSize);
    }
    public sealed record Symbol(string Name, uint Rva, string? Forwarder);

    public NativeDataExport[] DataExports()
    {
        var ambiguous = Exports.GroupBy(item => item.Name, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var result = new List<NativeDataExport>();
        // The PE export table has no sizes. Stop at the next exported address, at the section end, or at the image end.
        uint next = ImageSize;
        foreach (var group in Exports.GroupBy(item => item.Rva).OrderByDescending(group => group.Key))
        {
            uint rva = group.Key;
            if (rva == 0 || rva >= next) continue;
            var section = Sections.FirstOrDefault(item => rva >= item.Rva && rva < item.End);
            if (section is { Readable: true, Executable: false })
            {
                ulong span = Math.Min(section.End, next) - rva;
                int maxScalarBytes = span >= 8 ? 8 : span >= 4 ? 4 : span >= 2 ? 2 : 1;
                foreach (var item in group)
                {
                    if (item.Forwarder is null && !string.IsNullOrWhiteSpace(item.Name) && !ambiguous.Contains(item.Name))
                        result.Add(new(item.Name, rva, section.Name, section.Writable, maxScalarBytes));
                }
            }
            next = rva;
        }
        return result.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }
}
