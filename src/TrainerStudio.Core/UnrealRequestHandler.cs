namespace TrainerStudio.Core;

/// <summary>
/// Caches 4 KiB pages for the duration of one request. UObject headers, names and property tables are read many
/// times while walking the object array; the cache turns those into one process read per page.
/// </summary>
public sealed class UnrealPageCache(IUnrealMemory inner, int maximumPages = 16_384) : IUnrealMemory
{
    private const int PageSize = 4096, DirectReadBytes = 16 * 1024;
    private readonly Dictionary<ulong, byte[]?> pages = [];
    private ulong lastPage = ulong.MaxValue;
    private byte[]? lastBytes;

    /// <summary>Forget cached pages. Call at the start of each request and after every write.</summary>
    public void Clear()
    {
        pages.Clear();
        lastPage = ulong.MaxValue;
        lastBytes = null;
    }

    public bool TryRead(ulong address, Span<byte> destination)
    {
        if (destination.Length == 0) return true;
        if (destination.Length > DirectReadBytes) return inner.TryRead(address, destination);
        ulong end = address + (ulong)destination.Length;
        if (end < address) return false;
        ulong firstPage = address & ~(ulong)(PageSize - 1);
        if (firstPage == lastPage && lastBytes is not null && end <= firstPage + PageSize)
        {
            lastBytes.AsSpan((int)(address - firstPage), destination.Length).CopyTo(destination);
            return true;
        }
        for (ulong page = firstPage; page < end; page += PageSize)
        {
            byte[]? bytes;
            if (page == lastPage)
            {
                bytes = lastBytes;
            }
            else if (!pages.TryGetValue(page, out bytes))
            {
                if (pages.Count >= maximumPages) pages.Clear();
                bytes = new byte[PageSize];
                if (!inner.TryRead(page, bytes)) bytes = null;
                pages[page] = bytes;
                lastPage = page;
                lastBytes = bytes;
            }
            else
            {
                lastPage = page;
                lastBytes = bytes;
            }
            // An unreadable page can still hold a readable sub-range at an allocation edge; ask directly.
            if (bytes is null) return inner.TryRead(address, destination);
            ulong from = Math.Max(page, address), to = Math.Min(page + PageSize, end);
            bytes.AsSpan((int)(from - page), (int)(to - from)).CopyTo(destination[(int)(from - address)..]);
        }
        return true;
    }
}

/// <summary>Executes <see cref="UnrealRequest"/>s against discovered reflection. Shared by the trainer worker and tests.</summary>
public static class UnrealRequestHandler
{
    private const int ChunkSize = 65536;

    /// <param name="write">Performs a checked write; the worker routes it through the attached session's write guards.</param>
    public static UnrealResult Execute(UnrealReflection reflection, UnrealRequest request, Guid sessionId, ulong moduleBase,
        Action<ulong, byte[]> write, CancellationToken cancellation = default)
    {
        UnrealValidation.Validate(request);
        cancellation.ThrowIfCancellationRequested();
        switch (request.Operation)
        {
            case UnrealOperation.Describe:
                var layout = reflection.Layout;
                return new()
                {
                    Summary = new(layout.Describe(), reflection.ObjectCount, moduleBase, layout.NamePool, layout.ObjectArray),
                    Message = $"{layout.Describe()}; {reflection.ObjectCount:N0} object slots."
                };
            case UnrealOperation.FindObjects:
                return Find(reflection, request, sessionId, cancellation);
            case UnrealOperation.GetObject:
                return new() { Object = Info(reflection, Live(reflection, request.Object!, sessionId), sessionId) };
            case UnrealOperation.Properties:
            {
                ulong type = request.Object is { } handle ? reflection.ClassOf(Live(reflection, handle, sessionId))
                    : FindType(reflection, request.ClassName!, cancellation);
                var list = reflection.PropertiesOf(type)
                    .Select(property => new UnrealPropertyInfo(property.Name, property.Type, property.Offset, property.ElementSize, property.ArrayDim, property.Owner, property.Target))
                    .ToArray();
                return new() { Properties = list, Total = list.Length, Message = $"{reflection.ObjectName(type)} exposes {list.Length} reflected properties." };
            }
            case UnrealOperation.Read:
            {
                ulong obj = Live(reflection, request.Object!, sessionId);
                return new() { Value = Value(reflection, obj, request.Path!, sessionId) };
            }
            case UnrealOperation.Write:
            {
                ulong obj = Live(reflection, request.Object!, sessionId);
                var location = reflection.Resolve(obj, request.Path!);
                var (address, bytes) = reflection.EncodeWrite(location, request.Value!);
                write(address, bytes);
                reflection.Invalidate();
                return new() { Value = Value(reflection, obj, request.Path!, sessionId), Message = "Written." };
            }
            default: throw new ArgumentException("Unknown Unreal operation.");
        }
    }

    private static UnrealResult Find(UnrealReflection reflection, UnrealRequest request, Guid sessionId, CancellationToken cancellation)
    {
        string? className = string.IsNullOrWhiteSpace(request.ClassName) ? null : request.ClassName.Trim();
        string? name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim();
        bool pathLike = name is not null && (name.Contains('/') || name.Contains('.') || name.Contains(':'));
        var derives = new Dictionary<ulong, bool>();
        var page = new List<UnrealObjectInfo>();
        int total = 0, count = reflection.ObjectCount;
        for (int chunk = 0; chunk * ChunkSize < count; chunk++)
        {
            var objects = reflection.ObjectChunk(chunk);
            for (int slot = 0; slot < objects.Length; slot++)
            {
                if ((slot & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                ulong obj = objects[slot];
                if (obj == 0 || !request.IncludeDefaults && reflection.IsDefaultObject(obj)) continue;
                if (className is not null)
                {
                    ulong type = reflection.ClassOf(obj);
                    if (!derives.TryGetValue(type, out bool matches)) derives[type] = matches = reflection.Derives(type, className);
                    if (!matches) continue;
                }
                if (name is not null && !NameMatches(reflection, obj, name, request.Exact, pathLike)) continue;
                if (total++ >= request.Offset && page.Count < request.Count) page.Add(Info(reflection, obj, sessionId));
            }
        }
        string filter = string.Join(" and ", new[] { className is null ? null : $"class {className}", name is null ? null : $"name '{name}'" }.OfType<string>());
        return new() { Objects = page, Total = total, Message = total == 0 ? $"No live objects match {filter}." : $"{total:N0} live objects match {filter}." };
    }

    private static bool NameMatches(UnrealReflection reflection, ulong obj, string name, bool exact, bool pathLike)
    {
        string own = reflection.ObjectName(obj);
        if (exact) return own.Equals(name, StringComparison.OrdinalIgnoreCase) || pathLike && reflection.PathName(obj).Equals(name, StringComparison.OrdinalIgnoreCase);
        return own.Contains(name, StringComparison.OrdinalIgnoreCase) || pathLike && reflection.PathName(obj).Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Finds a class or struct by name, preferring native (/Script/) types when Blueprint types share the name.</summary>
    private static ulong FindType(UnrealReflection reflection, string name, CancellationToken cancellation)
    {
        ulong fallback = 0;
        int count = reflection.ObjectCount;
        for (int chunk = 0; chunk * ChunkSize < count; chunk++)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (ulong obj in reflection.ObjectChunk(chunk))
            {
                if (obj == 0 || !reflection.TryObjectName(obj, out string own) || !own.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!reflection.Derives(reflection.ClassOf(obj), "Struct")) continue;
                if (reflection.PathName(obj).StartsWith("/Script/", StringComparison.Ordinal)) return obj;
                if (fallback == 0) fallback = obj;
            }
        }
        return fallback != 0 ? fallback : throw new KeyNotFoundException($"No loaded class or struct is named '{name}'. Blueprint classes end in _C, e.g. BP_Player_C.");
    }

    private static ulong Live(UnrealReflection reflection, UnrealObjectHandle handle, Guid sessionId)
    {
        if (handle.SessionId != sessionId)
            throw new InvalidOperationException("This Unreal object came from an earlier attachment. Find it again after attaching.");
        if (!reflection.IsRegisteredObject(handle.Address, handle.Index))
            throw new InvalidOperationException("This Unreal object no longer exists; it was destroyed, unloaded or replaced when the level changed. Find it again.");
        return handle.Address;
    }

    private static UnrealValue Value(UnrealReflection reflection, ulong obj, string path, Guid sessionId)
    {
        var location = reflection.Resolve(obj, path);
        var (text, target, count) = reflection.ReadValue(location);
        return new(path, location.Property.Type, location.Address, location.Property.ElementSize, text)
        {
            Object = target != 0 ? Info(reflection, target, sessionId) : null, Count = count
        };
    }

    internal static UnrealObjectInfo Info(UnrealReflection reflection, ulong obj, Guid sessionId)
    {
        var chain = reflection.ClassChainOf(reflection.ClassOf(obj));
        return new(new(obj, reflection.IndexOf(obj), sessionId), reflection.ObjectName(obj), chain.Count > 0 ? chain[0] : "<unknown>",
            reflection.PathName(obj), reflection.IsDefaultObject(obj)) { ClassChain = chain };
    }
}
