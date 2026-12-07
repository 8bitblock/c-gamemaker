using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static class NativeTargetService
{
    internal static async Task<NativeTargetInfo> ExecuteAsync(MemorySession session, NativeTargetRequest request,
        Func<bool> stillAuthorized, CancellationToken cancellation)
    {
        NativeTargetValidation.Validate(request);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!stillAuthorized() || !session.IsAlive)
                throw new InvalidOperationException("This native helper belongs to an expired attachment or script run.");
        }
        Check();
        bool x86 = request.ExpectedPointerSize == 4;
        string architecture = x86 ? "x86" : "x64";
        var machine = x86 ? Machine.I386 : Machine.Amd64;
        var magic = x86 ? PEMagic.PE32 : PEMagic.PE32Plus;
        if (session.PointerSize != request.ExpectedPointerSize)
            throw new NotSupportedException($"This native helper requires an {architecture} target.");
        if (!Path.GetFileName(session.ExecutablePath).Equals(request.ExpectedModule, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This helper was generated for a different executable. Attach its game before running it.");
        await using var file = new FileStream(session.ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation));
        if (!hash.Equals(request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The native game build changed. Create its helper DLL again before running this control.");
        file.Position = 0;
        // The hash covers the whole executable. Only its PE headers are needed for the loaded-image check.
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen, (int)Math.Min(file.Length, int.MaxValue));
        if (pe.HasMetadata || pe.PEHeaders.PEHeader is null || pe.PEHeaders.CoffHeader.Machine != machine ||
            pe.PEHeaders.PEHeader.Magic != magic)
            throw new InvalidOperationException($"The generated native helper requires an {architecture} native Windows executable.");
        var module = session.Modules().SingleOrDefault(item =>
            Path.GetFullPath(item.Path).Equals(Path.GetFullPath(session.ExecutablePath), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The attached executable module is no longer available.");
        if (module.Size != pe.PEHeaders.PEHeader.SizeOfImage)
            throw new InvalidOperationException("The running game does not match the generated executable image. Restart the game after updating it.");
        // Compare the loaded identity as well as the file. A launcher can leave an older image running during an update.
        var dos = session.Read(module.Address, 64, session.Id);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(0x3c));
        if (dos[0] != 'M' || dos[1] != 'Z' || offset is < 64 or > 1024 * 1024 || (uint)offset + 88u > module.Size)
            throw new InvalidDataException("The running native executable has an invalid PE header.");
        var header = session.Read(checked(module.Address + (uint)offset), 88, session.Id);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x4550 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != (ushort)machine ||
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8)) != pe.PEHeaders.CoffHeader.TimeDateStamp ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(24)) != (ushort)magic ||
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24 + 56)) != pe.PEHeaders.PEHeader.SizeOfImage)
            throw new InvalidOperationException("The running native executable differs from this helper's build. Restart the game and regenerate its helper.");
        Check();
        return new(module.Address, module.Size, session.Id, session.ProcessId, session.PointerSize);
    }
}
