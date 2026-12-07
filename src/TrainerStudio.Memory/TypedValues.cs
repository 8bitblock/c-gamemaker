using System.Globalization;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

public static class TypedValues
{
    public static int Size(ValueKind kind) => kind.SizeInBytes();
    public static byte[] Parse(string value, ValueKind kind) => kind switch
    {
        ValueKind.Int8 => [unchecked((byte)sbyte.Parse(value, CultureInfo.InvariantCulture))],
        ValueKind.UInt8 => [byte.Parse(value, CultureInfo.InvariantCulture)],
        ValueKind.Int16 => BitConverter.GetBytes(short.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.UInt16 => BitConverter.GetBytes(ushort.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.Int32 => BitConverter.GetBytes(int.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.UInt32 => BitConverter.GetBytes(uint.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.Int64 => BitConverter.GetBytes(long.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.UInt64 => BitConverter.GetBytes(ulong.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.Float32 => BitConverter.GetBytes(float.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.Float64 => BitConverter.GetBytes(double.Parse(value, CultureInfo.InvariantCulture)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static string Format(ReadOnlySpan<byte> value, ValueKind kind) => kind switch
    {
        ValueKind.Int8 => unchecked((sbyte)value[0]).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt8 => value[0].ToString(CultureInfo.InvariantCulture),
        ValueKind.Int16 => BitConverter.ToInt16(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt16 => BitConverter.ToUInt16(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.Int32 => BitConverter.ToInt32(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt32 => BitConverter.ToUInt32(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.Int64 => BitConverter.ToInt64(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.UInt64 => BitConverter.ToUInt64(value).ToString(CultureInfo.InvariantCulture),
        ValueKind.Float32 => BitConverter.ToSingle(value).ToString("R", CultureInfo.InvariantCulture),
        ValueKind.Float64 => BitConverter.ToDouble(value).ToString("R", CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static int Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ValueKind kind) => kind switch
    {
        ValueKind.Int8 => unchecked((sbyte)a[0]).CompareTo(unchecked((sbyte)b[0])),
        ValueKind.UInt8 => a[0].CompareTo(b[0]),
        ValueKind.Int16 => BitConverter.ToInt16(a).CompareTo(BitConverter.ToInt16(b)),
        ValueKind.UInt16 => BitConverter.ToUInt16(a).CompareTo(BitConverter.ToUInt16(b)),
        ValueKind.Int32 => BitConverter.ToInt32(a).CompareTo(BitConverter.ToInt32(b)),
        ValueKind.UInt32 => BitConverter.ToUInt32(a).CompareTo(BitConverter.ToUInt32(b)),
        ValueKind.Int64 => BitConverter.ToInt64(a).CompareTo(BitConverter.ToInt64(b)),
        ValueKind.UInt64 => BitConverter.ToUInt64(a).CompareTo(BitConverter.ToUInt64(b)),
        ValueKind.Float32 => BitConverter.ToSingle(a).CompareTo(BitConverter.ToSingle(b)),
        ValueKind.Float64 => BitConverter.ToDouble(a).CompareTo(BitConverter.ToDouble(b)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static bool Matches(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> target, ValueKind kind, ScanComparison comparison) => comparison switch
    {
        ScanComparison.Unknown => true,
        ScanComparison.Changed => !current.SequenceEqual(previous),
        ScanComparison.Unchanged => current.SequenceEqual(previous),
        ScanComparison.Increased => Compare(current, previous, kind) > 0,
        ScanComparison.Decreased => Compare(current, previous, kind) < 0,
        ScanComparison.GreaterThan => Compare(current, target, kind) > 0,
        ScanComparison.LessThan => Compare(current, target, kind) < 0,
        _ => Compare(current, target, kind) == 0
    };
}
