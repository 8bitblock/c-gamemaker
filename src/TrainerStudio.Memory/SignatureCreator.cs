using System.ComponentModel;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

/// <summary>Builds a conservative signature around a known module value/root without writing memory.</summary>
public static class SignatureCreator
{
    public static CreatedSignature Create(MemorySession session, CreateSignatureRequest request, CancellationToken cancellation = default) =>
        Create(new SessionRecipeMemory(session), request, cancellation);

    internal static CreatedSignature Create(IRecipeMemory memory, CreateSignatureRequest request, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SessionId == Guid.Empty || request.SessionId != memory.Id)
            throw new InvalidOperationException("The attachment changed. Create the signature again.");
        cancellation.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { return Capture(memory, request, deadline.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { return new(null, "Signature discovery reached its three-second limit; the existing recipe was retained.", memory.Id); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or OverflowException or FormatException)
        { return new(null, "No verified portable signature: " + ex.Message, memory.Id); }
    }

    private static CreatedSignature Capture(IRecipeMemory memory, CreateSignatureRequest request, CancellationToken cancellation)
    {
        var original = request.Recipe ?? throw new ArgumentException("A known address recipe is required.");
        if (!Enum.IsDefined(request.ValueKind)) throw new ArgumentException("The numeric value type is not supported.");
        int valueSize = TypedValues.Size(request.ValueKind);
        var modules = memory.Modules();
        TargetModule module;
        ulong root;
        if (original.Kind == AddressKind.Absolute)
        {
            if (original.SessionId != memory.Id) throw new ArgumentException("The raw address belongs to an earlier attachment.");
            var owners = modules.Where(item => Contains(item, original.Address, valueSize)).ToArray();
            if (owners.Length != 1) throw new ArgumentException("The value is outside a unique loaded module. Find a module-rooted pointer path first.");
            module = owners[0]; root = original.Address;
        }
        else
        {
            module = AddressRecipeResolver.FindModule(modules, original.Module);
            root = original.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain
                ? module.Address : MemorySession.AddOffset(module.Address, original.Offset);
        }
        if (string.IsNullOrWhiteSpace(module.Name) || module.Name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            modules.Count(item => string.Equals(item.Name, module.Name, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new ArgumentException("The module basename is ambiguous; a machine-specific path cannot become a portable signature.");

        ulong expected = AddressRecipeResolver.Resolve(memory, original, cancellation);
        if (request.ExpectedAddress is { } selected && expected != selected)
            throw new InvalidOperationException("This recipe no longer reaches the selected value. Search again.");
        if (original.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain)
        {
            var portable = original with
            {
                Module = module.Name, Address = 0, SessionId = null, Offset = 0,
                PointerOffsets = original.Kind == AddressKind.PatternPointerChain ? [.. original.PointerOffsets] : []
            };
            if (AddressRecipeResolver.Resolve(memory, portable, cancellation) != expected)
                throw new InvalidOperationException("The target moved during verification. Try again when the value is stable.");
            return new(portable, "Existing signature resolved uniquely and the numeric value was readable. It will be checked again on use.",
                memory.Id, TypedValues.Format(memory.Read(expected, valueSize), request.ValueKind));
        }
        if (original.Kind is not (AddressKind.Absolute or AddressKind.ModuleOffset or AddressKind.PointerChain))
            throw new ArgumentException("This recipe cannot be converted to a signature.");

        bool pointer = original.Kind == AddressKind.PointerChain;
        int rootSize = pointer ? memory.PointerSize : valueSize;
        if (!Contains(module, root, rootSize))
            throw new ArgumentException("The value or pointer root is outside its module. A fixed offset into a heap is not portable.");
        var span = ReadableCaptureSpan(memory, module, root, rootSize, cancellation);
        // Prefer an eight-byte mask even on x86. At the end of a readable span,
        // mask through the final byte and keep all fixed evidence on the other side.
        int maskedSize = pointer ? (int)Math.Min(8UL, span.End - root) : valueSize;
        string lastFailure = "No sufficiently distinctive surrounding bytes were found.";
        var sizes = new[] { 32, 48, 64, 96, 128 }.Select(n => (int)Math.Min((ulong)n, span.End - span.Start)).Distinct();
        foreach (int windowSize in sizes)
        {
            cancellation.ThrowIfCancellationRequested();
            if (windowSize < maskedSize + 16) continue;
            ulong roomBefore = root - span.Start;
            ulong before = Math.Min(roomBefore, (ulong)((windowSize - maskedSize) / 2));
            ulong start = root - before;
            ulong latestStart = span.End - (ulong)windowSize;
            start = Math.Min(start, latestStart);
            int maskOffset = checked((int)(root - start));
            byte[] window = memory.Read(start, windowSize);
            var fixedBytes = window.Where((_, index) => index < maskOffset || index >= maskOffset + maskedSize).ToArray();
            if (fixedBytes.Length < 16 || fixedBytes.Distinct().Count() < 6 || fixedBytes.Count(value => value is not (0 or 255)) < 8)
                continue;
            string pattern = string.Join(" ", window.Select((value, index) =>
                index >= maskOffset && index < maskOffset + maskedSize ? "??" : value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
            var candidate = new AddressRecipe
            {
                Kind = pointer ? AddressKind.PatternPointerChain : AddressKind.Pattern,
                Module = module.Name, Pattern = pattern, PatternOffset = maskOffset,
                PointerOffsets = pointer ? [.. original.PointerOffsets] : []
            };
            try
            {
                ulong actual = AddressRecipeResolver.Resolve(memory, candidate, cancellation);
                if (actual != expected || AddressRecipeResolver.Resolve(memory, original, cancellation) != expected)
                    throw new InvalidOperationException("The target moved during signature verification. Try again when the value is stable.");
                return new(candidate, "Created a unique signature with the value/root bytes wildcarded. It can follow relocated data while its surrounding layout remains recognizable.",
                    memory.Id, TypedValues.Format(memory.Read(actual, valueSize), request.ValueKind));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("matches multiple locations", StringComparison.Ordinal))
            { lastFailure = "The surrounding bytes match more than one location."; }
        }
        return new(null, lastFailure + " The existing recipe was retained.", memory.Id);
    }

    private static (ulong Start, ulong End) ReadableCaptureSpan(IRecipeMemory memory, TargetModule module, ulong root, int rootSize, CancellationToken cancellation)
    {
        const ulong largestWindow = 128;
        ulong first = root - Math.Min(root - module.Address, largestWindow - 1);
        ulong last = root + Math.Min(checked(module.Address + module.Size) - root, largestWindow);
        ulong spanStart = first, spanEnd = first;
        foreach (var region in memory.Regions(first, last))
        {
            cancellation.ThrowIfCancellationRequested();
            ulong start = Math.Max(first, region.Address);
            ulong end = Math.Min(last, checked(region.Address + region.Size));
            if (end <= start) continue;
            if (start > spanEnd)
            {
                if (start > root) break;
                spanStart = start;
            }
            spanEnd = end;
            if (spanEnd == last) break;
        }
        if (spanEnd < checked(root + (ulong)rootSize))
            throw new InvalidOperationException("The complete value or pointer root must be inside contiguous readable module memory.");
        return (spanStart, spanEnd);
    }

    private static bool Contains(TargetModule module, ulong address, int size) =>
        address >= module.Address && (ulong)size <= module.Size && address - module.Address <= module.Size - (ulong)size;
}
