using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

/// <summary>A read-only guard, or an equal-size replacement after the expected bytes match.</summary>
public sealed record MemoryCompareRange(ulong Address, byte[] Expected, byte[]? Replacement = null);
public sealed record MemoryCodeRange(string Module, uint Rva, uint Length,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedSha256 = null);
public sealed record MemoryCompareWriteRequest(IReadOnlyList<MemoryCompareRange> Ranges, Guid? SessionId = null,
    IReadOnlyList<MemoryCodeRange>? ForbiddenCodeRanges = null);
public enum MemoryCompareWriteOutcome { Applied, NotApplied, RolledBack, Uncertain }
public sealed record MemoryCompareWriteResult(MemoryCompareWriteOutcome Outcome, string Message, Guid SessionId)
{
    public bool Applied => Outcome == MemoryCompareWriteOutcome.Applied;
    public bool Uncertain => Outcome == MemoryCompareWriteOutcome.Uncertain;
}
public sealed record MemoryReadBytesRequest(ulong Address, int Count, Guid? SessionId = null);

/// <summary>The broker's completed outcome could not be received. Never retry the write automatically.</summary>
public sealed class MemoryCompareWriteUncertainException(string detail) : IOException(
    "The compare-write outcome could not be received; target state is uncertain. Do not retry. Inspect the broker completion log and target state first. " + detail);

public static class MemoryCompareValidation
{
    public const int MaximumRanges = 64;
    public const int MaximumBytes = 4096;
    public const int MaximumHashedCodeBytes = 1024 * 1024;
    public static void Validate(MemoryCompareWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Ranges is null || request.Ranges.Count is < 1 or > MaximumRanges)
            throw new ArgumentException("A compare-write needs 1–64 byte ranges.");
        int bytes = 0, writes = 0;
        foreach (var range in request.Ranges)
        {
            if (range is null || range.Expected is null || range.Expected.Length is < 1 or > MaximumBytes ||
                range.Address == 0 || range.Address >= 0x0000800000000000UL || (ulong)range.Expected.Length > 0x0000800000000000UL - range.Address)
                throw new ArgumentException("Each compare range needs 1–4096 bytes within a valid user address span.");
            bytes += range.Expected.Length;
            if (bytes > MaximumBytes) throw new ArgumentException("A compare-write may inspect at most 4096 total bytes.");
            if (range.Replacement is { } replacement)
            {
                if (replacement.Length != range.Expected.Length) throw new ArgumentException("Replacement bytes must have exactly the expected length; storage cannot be resized.");
                writes++;
            }
        }
        if (writes == 0) throw new ArgumentException("A compare-write needs at least one replacement range.");
        for (int i = 0; i < request.Ranges.Count; i++)
        for (int j = i + 1; j < request.Ranges.Count; j++)
        {
            var first = request.Ranges[i]; var second = request.Ranges[j];
            ulong start = Math.Max(first.Address, second.Address);
            ulong end = Math.Min(first.Address + (ulong)first.Expected.Length, second.Address + (ulong)second.Expected.Length);
            if (start >= end) continue;
            if (first.Replacement is not null && second.Replacement is not null) throw new ArgumentException("Replacement ranges must not overlap.");
            int length = checked((int)(end - start));
            if (!first.Expected.AsSpan((int)(start - first.Address), length).SequenceEqual(second.Expected.AsSpan((int)(start - second.Address), length)))
                throw new ArgumentException("Overlapping guards and replacements must agree on all expected bytes.");
        }
        ValidateCodeRanges(request.ForbiddenCodeRanges);
    }
    public static void ValidateCodeRanges(IReadOnlyList<MemoryCodeRange>? code)
    {
        if (code is not null)
        {
            if (code.Count > MaximumRanges) throw new ArgumentException("At most 64 protected code ranges are allowed.");
            ulong hashedBytes = 0;
            foreach (var range in code)
            {
                if (range is null || string.IsNullOrWhiteSpace(range.Module) || range.Module.Length > 256 ||
                    range.Module.IndexOfAny(['/', '\\', ':']) >= 0 || range.Module.Any(char.IsControl) || range.Length == 0 ||
                    (ulong)range.Rva + range.Length > 0x100000000UL)
                    throw new ArgumentException("A protected code range requires a module basename and a valid nonempty RVA span.");
                if (range.ExpectedSha256 is { } hash)
                {
                    if (hash.Length != 64 || hash.Any(character => !char.IsAsciiHexDigit(character)))
                        throw new ArgumentException("A protected code hash must contain exactly 64 hexadecimal characters.");
                    hashedBytes += range.Length;
                    if (hashedBytes > MaximumHashedCodeBytes) throw new ArgumentException("Protected code hashes may cover at most 1 MiB in total.");
                }
            }
        }
    }
}
