using System.Globalization;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static class ScanOptions
{
    public static ScanRequest Create(ValueKind kind, ScanComparison comparison, string value, string startText, string endText, string limitText, bool aligned, bool writable, MemoryModule? module = null)
    {
        ulong ParseAddress(string text) => string.IsNullOrWhiteSpace(text) ? 0 : text.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(text.Trim()[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : ulong.Parse(text.Trim(), CultureInfo.InvariantCulture);
        ulong start = ParseAddress(startText), end = ParseAddress(endText);
        if (end != 0 && end <= start) throw new ArgumentException("The end address must follow the start address.");
        if (!int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit) || limit is < 1 or > 5_000_000)
            throw new ArgumentException("Result limit must be between 1 and 5,000,000.");
        if (module is not null)
        {
            ulong moduleEnd = checked(module.Address + module.Size);
            start = Math.Max(start, module.Address); end = end == 0 ? moduleEnd : Math.Min(end, moduleEnd);
            if (end <= start) throw new ArgumentException("The address range does not overlap the selected module.");
        }
        return new(kind, comparison, value, start, end, limit, aligned, writable);
    }
}
