namespace BloonsTD6.Loader;

internal sealed record ModuleImage(string Path, ulong Base, uint Size);

internal static class ModuleAddress
{
    // GetProcAddress can resolve a forwarded export into KernelBase rather than
    // Kernel32. Use the module that actually contains the callable local address.
    internal static ulong Resolve(ulong localAddress, IReadOnlyList<ModuleImage> local, IReadOnlyList<ModuleImage> target)
    {
        var containing = local.Where(module => localAddress >= module.Base && localAddress - module.Base < module.Size).ToArray();
        if (containing.Length != 1) throw new InvalidOperationException("LoadLibraryW did not resolve inside one known local module.");
        var source = containing[0];
        var matches = target.Where(module => SamePath(module.Path, source.Path)).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("The target does not contain the same LoadLibraryW system module path.");
        ulong offset = localAddress - source.Base;
        if (offset >= matches[0].Size) throw new InvalidOperationException("The target system module does not contain the LoadLibraryW offset.");
        return checked(matches[0].Base + offset);
    }

    internal static bool SamePath(string first, string second) =>
        string.Equals(System.IO.Path.GetFullPath(first), System.IO.Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
}
