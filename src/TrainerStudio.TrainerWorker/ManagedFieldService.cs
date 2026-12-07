using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Diagnostics.Runtime;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

/// <summary>Each request owns its pause, runtime inspection, write, and read-back. No heap address escapes.</summary>
internal static partial class ManagedFieldService
{
    public static ManagedFieldValue Execute(MemorySession session, ManagedFieldRequest request,
        CancellationToken cancellation = default, Func<bool>? authorized = null,
        IReadOnlyList<ManagedFieldPrecondition>? preconditions = null)
    {
        ManagedFieldValidation.Validate(request);
        foreach (var condition in preconditions ?? [])
        {
            ManagedFieldValidation.Validate(condition.Recipe);
            _ = ManagedFieldValidation.NormalizeValue(condition.Recipe, condition.Expected);
            if (condition.Alternative is not null) _ = ManagedFieldValidation.NormalizeValue(condition.Recipe, condition.Alternative);
        }
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "TrainerStudio.TrainerWorker", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Managed field actions must run inside the disposable trainer worker.");
        Guid identity = session.Id;
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        _ = process.Handle;
        // An x86 CLR can only be inspected from an x86 process. Start that resolver
        // before the pause so its process startup never extends the target stop.
        var resolver = session.PointerSize == 4 ? X86ManagedResolver.Ready() : null;
        return ManagedHeapRetry.Run(() => NativeStoppedProcess.Run(session.ProcessId, () => session.WithWriteTransaction(TryStoppedOperation)),
            Check, cancellation);

        ManagedFieldValue? TryStoppedOperation()
        {
            Check();
            RequireSameProcess(process, started, session.ExecutablePath);
            var memory = new SessionTargetReader(session, identity);
            // Generated helper context checks and its write share one stopped target
            // snapshot. A menu/player transition cannot occur between these reads and
            // the write, and the x86 resolver still returns addresses only to this owner.
            foreach (var condition in preconditions ?? [])
            {
                Check();
                var conditionLeaf = TryResolve(condition.Recipe);
                if (conditionLeaf is null) return null;
                Check();
                if (!condition.Accepts(ReadValue(memory, conditionLeaf.Address, condition.Recipe)))
                    throw new InvalidOperationException(condition.Message);
            }
            var leaf = TryResolve(request.Recipe);
            if (leaf is null) return null;
            if (request.Operation != ManagedFieldOperation.Read && leaf.ReadOnly)
                throw new InvalidOperationException("The current game metadata marks this value or containing struct as readonly. No write was performed.");
            ulong address = leaf.Address;
            Check();
            string before = ReadValue(memory, address, request.Recipe);
            ManagedFieldValidation.CheckBounds(request, before);
            string after = before;
            if (request.Operation != ManagedFieldOperation.Read)
            {
                after = request.Operation switch
                {
                    ManagedFieldOperation.Set => ManagedFieldValidation.NormalizeValue(request.Recipe, request.Value),
                    ManagedFieldOperation.Add => ManagedFieldValidation.Add(request.Recipe, before, request.Value),
                    ManagedFieldOperation.Toggle => ManagedFieldValidation.NormalizeValue(request.Recipe,
                        ManagedFieldValidation.Compare(request.Recipe, before, request.Value) == 0 ? request.AlternateValue : request.Value),
                    _ => throw new ArgumentException("Unsupported managed operation.")
                };
                ManagedFieldValidation.CheckBounds(request, after);
                Check();
                session.Write(address, TypedValues.Parse(request.Recipe.IsBoolean ? after == "true" ? "1" : "0" : after, request.Recipe.ValueKind), identity);
                Check();
                string actual = ReadValue(memory, address, request.Recipe);
                if (ManagedFieldValidation.Compare(request.Recipe, after, actual) != 0)
                    throw new IOException("The managed field read-back did not match the requested value. Inspect before retrying.");
                after = actual;
            }
            return new(after, request.Operation == ManagedFieldOperation.Read ? null : before, request.Recipe.ValueKind,
                request.Recipe.IsBoolean, PathName(request.Recipe), identity);
            // Only this read-only resolution stage can request another attempt.
            // Write errors and uncertain read-backs leave the transaction as failures.
            ResolvedManagedField? TryResolve(ManagedFieldRecipe recipe)
            {
                try
                {
                    return resolver is null ? ResolveLeaf(session.ProcessId, recipe, _ => memory, Check)
                        : X86ManagedResolver.Resolve(resolver, new(session.ProcessId, started, session.ExecutablePath, recipe));
                }
                catch (ManagedHeapBusyException) { return null; }
            }
        }

        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!session.IsAlive || request.SessionId is { } expected && expected != identity || authorized?.Invoke() == false)
                throw new InvalidOperationException("The managed operation is no longer authorized for this attached process session.");
            if (request.Operation != ManagedFieldOperation.Read && (!session.CanWrite || session.WritesPaused))
                throw new InvalidOperationException("Managed writes are paused or the process is read-only.");
        }
    }

    /// <summary>Rechecks, while the target is stopped, that the session's PID still names the attached process.</summary>
    internal static void RequireSameProcess(Process process, long started, string executablePath)
    {
        process.Refresh();
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started ||
            !string.Equals(process.MainModule?.FileName, executablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The attached process identity changed during managed inspection.");
    }

    /// <summary>Resolves a recipe to its current storage while the caller holds the target stopped.</summary>
    internal static ResolvedManagedField ResolveLeaf(int processId, ManagedFieldRecipe recipe,
        Func<DataTarget, IManagedTargetReader> memoryFor, Action check)
    {
        using var data = DataTarget.AttachToProcess(processId, suspend: false);
        using var runtime = CreateRuntime(data);
        var memory = memoryFor(data);
        var modules = runtime.EnumerateModules().Where(module =>
            string.Equals(Path.GetFileName(module.Name), recipe.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (modules.Length != 1) throw new InvalidOperationException($"Managed module '{recipe.Module}' is missing or ambiguous across loaded application domains.");
        var module = modules[0];
        var type = module.GetTypeByName(recipe.TypeName) ?? throw new InvalidOperationException($"Managed type '{recipe.TypeName}' is not loaded.");
        var roots = type.StaticFields.Where(field => field.Name == recipe.StaticField &&
            field.ContainingType.Name == recipe.TypeName).ToArray();
        if (roots.Length != 1) throw new InvalidOperationException($"Static field '{recipe.TypeName}.{recipe.StaticField}' is missing or ambiguous.");
        var root = roots[0];
        if (!root.IsInitialized(module.AppDomain)) throw new InvalidOperationException("The static root is not initialized. Load a game/session before using this action.");
        RequireDeclaredType(root, recipe.StaticFieldType);
        ulong address = root.GetAddress(module.AppDomain);
        if (address == 0) throw new InvalidOperationException("The static root has no initialized storage.");
        var leaf = FromField(root, address, false);
        foreach (var step in recipe.FieldPath)
        {
            check();
            leaf = ResolveStep(memory, runtime, leaf, step, check);
        }
        RequireLeafType(leaf, recipe);
        check();
        return new(leaf.Address, leaf.ReadOnly);
    }

    private static ClrRuntime CreateRuntime(DataTarget data)
    {
        if (data.ClrVersions.Length != 1) throw new NotSupportedException("Expected one loaded CLR/CoreCLR runtime. Mono, IL2CPP, native games, and multiple runtimes are not supported by managed field actions.");
        var info = data.ClrVersions[0];
        string runtimeDirectory = Path.GetDirectoryName(info.ModuleInfo.FileName) ?? "";
        string dac = Path.Combine(runtimeDirectory, info.Flavor == ClrFlavor.Core ? "mscordaccore.dll" : "mscordacwks.dll");
        if (!Path.IsPathFullyQualified(dac) || !File.Exists(dac))
            throw new FileNotFoundException("The matching local CLR diagnostic library is unavailable. Managed inspection does not download or substitute a DAC.", dac);
        var runtime = info.CreateRuntime(dac, ignoreMismatch: false);
        if (!runtime.Heap.CanWalkHeap)
        {
            runtime.Dispose();
            throw new ManagedHeapBusyException();
        }
        return runtime;
    }

    private static string ReadValue(IManagedTargetReader memory, ulong address, ManagedFieldRecipe recipe)
    {
        byte[] bytes = memory.Read(address, TypedValues.Size(recipe.ValueKind));
        if (recipe.IsBoolean) return bytes[0] switch { 0 => "false", 1 => "true", _ => throw new InvalidOperationException("The boolean field has an invalid storage value.") };
        return ManagedFieldValidation.NormalizeValue(recipe, TypedValues.Format(bytes, recipe.ValueKind));
    }
    private static bool IsReadOnly(ClrField field) => (field.Attributes & (FieldAttributes.InitOnly | FieldAttributes.Literal)) != 0;
    private static void RequireDeclaredType(ClrField field, string expected)
    {
        if (CanonicalTypeName(FieldTypeName(field)) != CanonicalTypeName(expected)) throw new InvalidOperationException($"Field '{field.Name}' changed declared type; expected '{expected}', found '{FieldTypeName(field)}'.");
    }
    private static string FieldTypeName(ClrField field) => field.Type?.Name ?? field.ElementType switch
    {
        ClrElementType.Boolean => "System.Boolean", ClrElementType.Int8 => "System.SByte", ClrElementType.UInt8 => "System.Byte",
        ClrElementType.Int16 => "System.Int16", ClrElementType.UInt16 => "System.UInt16", ClrElementType.Int32 => "System.Int32",
        ClrElementType.UInt32 => "System.UInt32", ClrElementType.Int64 => "System.Int64", ClrElementType.UInt64 => "System.UInt64",
        ClrElementType.Float => "System.Single", ClrElementType.Double => "System.Double", _ => ""
    };
    private static void RequireLeafType(Cursor field, ManagedFieldRecipe recipe)
    {
        ClrElementType actual = field.ElementType;
        if (recipe.EnumTypeName.Length != 0)
        {
            if (field.Type is not { IsEnum: true } enumType || enumType.Name != recipe.EnumTypeName)
                throw new InvalidOperationException("The enum field's declared type has changed.");
            var underlying = enumType.Fields.SingleOrDefault(member => member.Name == "value__") ?? throw new InvalidOperationException("The enum's underlying storage is unavailable.");
            actual = underlying.ElementType;
        }
        else if (field.Type?.IsEnum == true) throw new InvalidOperationException("A numeric field changed to an enum.");
        ClrElementType expected = recipe.IsBoolean ? ClrElementType.Boolean : recipe.ValueKind switch
        {
            ValueKind.Int8 => ClrElementType.Int8, ValueKind.UInt8 => ClrElementType.UInt8, ValueKind.Int16 => ClrElementType.Int16,
            ValueKind.UInt16 => ClrElementType.UInt16, ValueKind.Int32 => ClrElementType.Int32, ValueKind.UInt32 => ClrElementType.UInt32,
            ValueKind.Int64 => ClrElementType.Int64, ValueKind.UInt64 => ClrElementType.UInt64, ValueKind.Float32 => ClrElementType.Float,
            ValueKind.Float64 => ClrElementType.Double, _ => throw new ArgumentException("Unsupported managed value type.")
        };
        if (actual != expected || field.Size != TypedValues.Size(recipe.ValueKind))
            throw new InvalidOperationException("The managed value's numeric type or width has changed. No action was run.");
    }
    private static IEnumerable<ClrType> Ancestors(ClrType? type)
    {
        for (int depth = 0; type is not null && depth < 64; depth++, type = type.BaseType) yield return type;
    }
    private static bool DerivesFrom(ClrType? actual, string expected, string? module) => Ancestors(actual).Any(type =>
        type.Name == expected && (module is null || string.Equals(Path.GetFileName(type.Module?.Name), module, StringComparison.OrdinalIgnoreCase)));
    private static string PathName(ManagedFieldRecipe recipe) => ManagedCollectionValidation.PathName(recipe);
}
