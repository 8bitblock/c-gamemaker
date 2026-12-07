using System.ComponentModel;
using System.Security.Cryptography;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

// Called only while NativeStoppedProcess holds every target thread stopped.
// Verify the loaded bytes, so a matching game file cannot conceal a patched method.
internal static class NativeCodeIntegrity
{
    internal const int MaximumChunkBytes = 64 * 1024;
    internal static string? BlockReason(MemorySession session, IReadOnlyList<MemoryCodeRange> ranges,
        CancellationToken cancellation, Func<bool>? budgetAvailable = null) =>
        BlockReason(ranges, session.Modules, (address, count) => session.Read(address, count, session.Id), cancellation, budgetAvailable);

    internal static string? BlockReason(IReadOnlyList<MemoryCodeRange> ranges, Func<IReadOnlyList<TargetModule>> modules,
        Func<ulong, int, byte[]> read, CancellationToken cancellation, Func<bool>? budgetAvailable = null)
    {
        MemoryCompareValidation.ValidateCodeRanges(ranges);
        if (!ranges.Any(range => range.ExpectedSha256 is not null)) return null;
        try
        {
            if (!Allowed()) return BudgetFailure;
            var loaded = modules();
            foreach (var range in ranges.Where(range => range.ExpectedSha256 is not null))
            {
                if (!Allowed()) return BudgetFailure;
                var matches = loaded.Where(module => module.Name.Equals(range.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1 || (ulong)range.Rva + range.Length > matches[0].Size)
                    return "A hashed code range is absent, ambiguous, or outside its loaded module; no changes applied.";
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                ulong address = checked(matches[0].Address + range.Rva);
                for (uint offset = 0; offset < range.Length;)
                {
                    if (!Allowed()) return BudgetFailure;
                    int count = (int)Math.Min((uint)MaximumChunkBytes, range.Length - offset);
                    byte[] bytes = read(checked(address + offset), count);
                    if (bytes.Length != count) return "A hashed code range could not be read completely; no changes applied.";
                    hash.AppendData(bytes);
                    offset += (uint)count;
                }
                if (!Allowed()) return BudgetFailure;
                string actual = Convert.ToHexString(hash.GetHashAndReset());
                if (!string.Equals(actual, range.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    return $"Loaded code bytes changed in {range.Module} at RVA 0x{range.Rva:X}; no changes applied.";
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or OverflowException or CryptographicException)
        { return "Loaded code identity could not be verified; no changes applied. " + error.GetBaseException().Message; }

        bool Allowed() { cancellation.ThrowIfCancellationRequested(); return budgetAvailable?.Invoke() != false; }
    }
    private const string BudgetFailure = "Code verification exceeded its time budget or the operation was canceled; no changes applied.";
}
