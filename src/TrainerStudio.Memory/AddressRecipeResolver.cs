using TrainerStudio.Core;

namespace TrainerStudio.Memory;

internal interface IRecipeMemory
{
    Guid Id { get; }
    int PointerSize { get; }
    IReadOnlyList<TargetModule> Modules();
    IEnumerable<MemoryRegion> Regions(ulong start, ulong end);
    byte[] Read(ulong address, int count);
}

internal sealed class SessionRecipeMemory(MemorySession session) : IRecipeMemory
{
    public Guid Id => session.Id;
    public int PointerSize => session.PointerSize;
    public IReadOnlyList<TargetModule> Modules() => session.Modules();
    public IEnumerable<MemoryRegion> Regions(ulong start, ulong end) => session.Regions(start, end, requireComplete: true);
    public byte[] Read(ulong address, int count) => session.Read(address, count, session.Id);
}

/// <summary>Resolves saved recipes without caching addresses across runs or objects.</summary>
internal static class AddressRecipeResolver
{
    public static ulong Resolve(IRecipeMemory memory, AddressRecipe recipe, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        cancellation.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(recipe.Kind)) throw new ArgumentException("The address recipe kind is not supported.");
        if (recipe.PatternRelative32 && recipe.Kind != AddressKind.PatternPointerChain)
            throw new ArgumentException("Relative displacements require a pattern pointer recipe.");
        if (recipe.Kind == AddressKind.Absolute)
        {
            if (recipe.SessionId != memory.Id) throw new InvalidOperationException("Absolute addresses are valid only in the session where they were discovered.");
            memory.Read(recipe.Address, 1); return recipe.Address;
        }
        if (recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 32 ||
            recipe.Kind == AddressKind.PointerChain && recipe.PointerOffsets.Count == 0)
            throw new ArgumentException("A pointer recipe needs 1–32 offsets; a pattern pointer recipe accepts up to 32.");
        if (recipe.Kind == AddressKind.PatternPointerChain && recipe.PointerOffsets.Count == 0 && !recipe.PatternRelative32)
            throw new ArgumentException("A pattern pointer recipe needs a pointer offset or a relative32 displacement.");
        var module = FindModule(memory.Modules(), recipe.Module);
        ulong address;
        if (recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain)
        {
            address = MemorySession.AddOffset(FindUniquePattern(memory, module, recipe.Pattern, cancellation), recipe.PatternOffset);
            if (recipe.PatternRelative32)
            {
                cancellation.ThrowIfCancellationRequested();
                int displacement = BitConverter.ToInt32(memory.Read(address, sizeof(int)));
                address = MemorySession.AddOffset(checked(address + sizeof(int)), displacement);
            }
        }
        else address = MemorySession.AddOffset(module.Address, recipe.Offset);
        if (recipe.Kind is AddressKind.PointerChain or AddressKind.PatternPointerChain)
            foreach (long offset in recipe.PointerOffsets)
            {
                cancellation.ThrowIfCancellationRequested();
                byte[] bytes = memory.Read(address, memory.PointerSize);
                ulong pointer = memory.PointerSize == 4 ? BitConverter.ToUInt32(bytes) : BitConverter.ToUInt64(bytes);
                if (pointer == 0) throw new InvalidOperationException("The pointer path is currently unavailable (null pointer).");
                address = MemorySession.AddOffset(pointer, offset);
            }
        cancellation.ThrowIfCancellationRequested();
        memory.Read(address, 1); return address;
    }

    internal static TargetModule FindModule(IReadOnlyList<TargetModule> modules, string name)
    {
        var matches = modules.Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.Path, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) throw new InvalidOperationException($"Module '{name}' was not found.");
        if (matches.Length > 1) throw new InvalidOperationException($"Module name '{name}' is ambiguous. Use its full path.");
        return matches[0];
    }

    internal static byte?[] ParsePattern(string? pattern)
    {
        if (pattern is null || pattern.Length > 16_384) throw new ArgumentException("Use a byte pattern containing 1–4096 bytes.");
        var parts = pattern.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 4096 || parts.All(x => x is "?" or "??") ||
            parts.Any(x => x is not ("?" or "??") && (x.Length != 2 || !x.All(Uri.IsHexDigit))))
            throw new ArgumentException("Use a byte pattern containing at least one concrete byte (maximum 4096 bytes).");
        return parts.Select(x => x is "?" or "??" ? (byte?)null : Convert.ToByte(x, 16)).ToArray();
    }

    public static ulong FindUniquePattern(IRecipeMemory memory, TargetModule module, string pattern, CancellationToken cancellation)
    {
        byte?[] bytes = ParsePattern(pattern);
        // Searching for a whole fixed run avoids checking every byte of common
        // prefixes (padding, instruction prefixes) one candidate at a time.
        int anchorStart = 0, anchorLength = 0, run = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            run = bytes[i].HasValue ? run + 1 : 0;
            if (run > anchorLength) { anchorStart = i - run + 1; anchorLength = run; }
        }
        var anchor = new byte[anchorLength];
        for (int i = 0; i < anchor.Length; i++) anchor[i] = bytes[anchorStart + i]!.Value;
        var concrete = bytes.Select((value, index) => (value, index))
            .Where(item => item.value.HasValue && (item.index < anchorStart || item.index >= anchorStart + anchorLength)).ToArray();
        ulong? found = null;
        const int chunkSize = 64 * 1024;
        var window = new byte[(int)Math.Min(module.Size, chunkSize) + bytes.Length - 1];
        int tail = 0; ulong previousEnd = 0;
        foreach (var region in memory.Regions(module.Address, checked(module.Address + module.Size)))
        {
            cancellation.ThrowIfCancellationRequested();
            if (region.Address != previousEnd) tail = 0;
            ulong regionEnd = checked(region.Address + region.Size);
            for (ulong cursor = region.Address; cursor < regionEnd;)
            {
                cancellation.ThrowIfCancellationRequested();
                int length = (int)Math.Min((ulong)chunkSize, regionEnd - cursor);
                byte[] block;
                try { block = memory.Read(cursor, length); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentOutOfRangeException)
                { throw new InvalidOperationException("The module could not be scanned completely. A unique signature cannot be confirmed; retry after the game finishes loading.", ex); }
                if (block.Length != length) throw new InvalidOperationException("The module scan returned an incomplete read. A unique signature cannot be confirmed.");
                block.CopyTo(window, tail);
                var data = window.AsSpan(0, tail + length);
                ulong baseAddress = cursor - (ulong)tail;
                int finalStart = data.Length - bytes.Length;
                for (int start = 0; start <= finalStart;)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int hit = data.Slice(start + anchorStart, finalStart - start + anchorLength).IndexOf(anchor);
                    if (hit < 0) break;
                    int candidateIndex = start + hit;
                    bool match = true;
                    foreach (var item in concrete)
                        if (data[candidateIndex + item.index] != item.value!.Value) { match = false; break; }
                    if (match)
                    {
                        ulong candidate = checked(baseAddress + (ulong)candidateIndex);
                        if (found is { } earlier && candidate != earlier)
                            throw new InvalidOperationException("The byte pattern matches multiple locations. Refine it before writing.");
                        found = candidate;
                    }
                    start = candidateIndex + 1;
                }
                tail = Math.Min(bytes.Length - 1, data.Length);
                data[^tail..].CopyTo(window);
                cursor += (ulong)length; previousEnd = cursor;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return found ?? throw new InvalidOperationException("The byte pattern did not match this build.");
    }
}
