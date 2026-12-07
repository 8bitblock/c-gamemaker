using Microsoft.Diagnostics.Runtime;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

/// <summary>Bounded target reads used while resolving managed metadata. Pointer width follows the target.</summary>
internal interface IManagedTargetReader
{
    int PointerSize { get; }
    byte[] Read(ulong address, int count);
}

/// <summary>Reads through the attached session, so every read keeps its session identity check.</summary>
internal sealed class SessionTargetReader(MemorySession session, Guid identity) : IManagedTargetReader
{
    public int PointerSize => session.PointerSize;
    public byte[] Read(ulong address, int count) => session.Read(address, count, identity);
}

/// <summary>Reads through CLRMD's own process reader. Used by the x86 resolver, which has no memory session.</summary>
internal sealed class ClrTargetReader(IDataReader reader) : IManagedTargetReader
{
    public int PointerSize => reader.PointerSize;
    public byte[] Read(ulong address, int count)
    {
        var bytes = new byte[count];
        if (reader.Read(address, bytes) != count) throw new IOException($"Could not read {count} bytes at 0x{address:X}.");
        return bytes;
    }
}

internal static partial class ManagedFieldService
{
    private static ulong ReadPointer(IManagedTargetReader memory, ulong address) => memory.PointerSize == 4
        ? BitConverter.ToUInt32(memory.Read(address, 4))
        : BitConverter.ToUInt64(memory.Read(address, 8));
}
