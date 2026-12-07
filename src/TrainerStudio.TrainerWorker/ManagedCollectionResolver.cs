using System.Diagnostics;
using Microsoft.Diagnostics.Runtime;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static partial class ManagedFieldService
{
    private sealed record Cursor(ulong Address, ClrType? Type, ClrElementType ElementType, int Size,
        bool IsReference, bool ReadOnly, string Name);
    private sealed record Collection(ClrArray Array, int Count, ClrType ElementType);
    private static Cursor FromField(ClrField field, ulong address, bool inheritedReadonly) =>
        new(address, field.Type, field.ElementType, field.Size, field.IsObjectReference,
            inheritedReadonly || IsReadOnly(field), field.Name ?? "field");
    private static string CanonicalTypeName(string name) => name.Replace("`1", "", StringComparison.Ordinal);

    private static ClrObject ReadObject(IManagedTargetReader memory, ClrRuntime runtime, Cursor cursor, ulong? knownPointer = null)
    {
        if (!cursor.IsReference) throw new InvalidOperationException($"'{cursor.Name}' is not an object reference.");
        ulong pointer = knownPointer ?? ReadPointer(memory, cursor.Address);
        if (pointer == 0) throw new InvalidOperationException($"'{cursor.Name}' is null. Its game object is not currently available.");
        var value = runtime.Heap.GetObject(pointer);
        if (!value.IsValid || value.Type is null || cursor.Type is null ||
            !Ancestors(value.Type).Any(type => CanonicalTypeName(type.Name ?? "") == CanonicalTypeName(cursor.Type.Name ?? "")))
            throw new InvalidOperationException($"'{cursor.Name}' does not reference the expected managed object type.");
        return value;
    }
    private static Cursor ResolveStep(IManagedTargetReader memory, ClrRuntime runtime, Cursor cursor,
        ManagedFieldStep step, Action check)
    {
        if (step.Kind != ManagedFieldStepKind.Field)
        {
            var collection = OpenCollection(memory, runtime, cursor, step);
            var selector = step.Selector ?? throw new ArgumentException("Choose a collection item before running this action.");
            int index = selector.Kind switch
            {
                ManagedElementSelection.Index => selector.Index,
                ManagedElementSelection.StaticFieldIndex => ReadCurrentIndex(memory, runtime, selector.StaticIndex!, check),
                ManagedElementSelection.Key => FindKey(memory, runtime, collection, selector.Key!, check),
                _ => throw new ArgumentException("Unsupported collection selector.")
            };
            return Element(collection, index);
        }
        ClrType container; ulong containerAddress; bool interior;
        if (cursor.IsReference)
        {
            var value = ReadObject(memory, runtime, cursor);
            container = value.Type!; containerAddress = value.Address; interior = false;
        }
        else if (cursor.Type is { IsValueType: true, IsEnum: false, IsPrimitive: false } structure)
        { container = structure; containerAddress = cursor.Address; interior = true; }
        else throw new NotSupportedException($"'{cursor.Name}' is not a traversable named object or struct field.");
        var declaring = Ancestors(container).Where(type => type.Name == step.DeclaringType &&
            string.Equals(Path.GetFileName(type.Module?.Name), step.DeclaringModule, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (declaring.Length != 1) throw new InvalidOperationException($"Declaring type '{step.DeclaringType}' from '{step.DeclaringModule}' no longer matches this object.");
        var fields = declaring[0].Fields.Where(field => field.Name == step.Name && field.ContainingType.Name == step.DeclaringType &&
            string.Equals(Path.GetFileName(field.ContainingType.Module?.Name), step.DeclaringModule, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (fields.Length != 1) throw new InvalidOperationException($"Field '{step.DeclaringType}.{step.Name}' is missing or ambiguous.");
        var found = fields[0]; RequireDeclaredType(found, step.FieldType);
        ulong address = found.GetAddress(containerAddress, interior);
        if (address == 0) throw new InvalidOperationException($"Field '{step.Name}' has no storage address.");
        return FromField(found, address, interior && cursor.ReadOnly);
    }
    private static int ReadCurrentIndex(IManagedTargetReader memory, ClrRuntime runtime, ManagedStaticIndex index, Action check)
    {
        check();
        var modules = runtime.EnumerateModules().Where(module => string.Equals(Path.GetFileName(module.Name), index.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (modules.Length != 1) throw new InvalidOperationException("The current player index module is missing or ambiguous.");
        var module = modules[0];
        var type = module.GetTypeByName(index.TypeName) ?? throw new InvalidOperationException("The current player index type is not loaded.");
        var fields = type.StaticFields.Where(field => field.Name == index.Field && field.ContainingType.Name == index.TypeName).ToArray();
        if (fields.Length != 1 || fields[0].ElementType != ClrElementType.Int32 || fields[0].Size != 4 || !fields[0].IsInitialized(module.AppDomain))
            throw new InvalidOperationException("The current player index is not an initialized, unique Int32 field.");
        ulong address = fields[0].GetAddress(module.AppDomain);
        if (address == 0) throw new InvalidOperationException("The current player index has no initialized storage.");
        check();
        return BitConverter.ToInt32(memory.Read(address, 4));
    }
    private static Collection OpenCollection(IManagedTargetReader memory, ClrRuntime runtime, Cursor cursor, ManagedFieldStep step)
    {
        var value = ReadObject(memory, runtime, cursor);
        var type = value.Type!;
        int? count = null;
        if (step.Kind == ManagedFieldStepKind.ListElement)
        {
            string module = Path.GetFileName(type.Module?.Name) ?? "";
            if (module is not ("System.Private.CoreLib.dll" or "mscorlib.dll") ||
                CanonicalTypeName(type.Name ?? "") != "System.Collections.Generic.List<" + CanonicalTypeName(step.ElementType!) + ">")
                throw new InvalidOperationException("The collection is not the expected exact BCL List<T> type.");
            var size = type.Fields.SingleOrDefault(field => field.Name == "_size" && field.ContainingType == type);
            var items = type.Fields.SingleOrDefault(field => field.Name == "_items" && field.ContainingType == type);
            if (size is null || items is null || size.ElementType != ClrElementType.Int32 || size.Size != 4 || !items.IsObjectReference)
                throw new InvalidOperationException("The runtime List<T> storage shape is unsupported.");
            count = BitConverter.ToInt32(memory.Read(size.GetAddress(value.Address), 4));
            value = ReadObject(memory, runtime, FromField(items, items.GetAddress(value.Address), false));
            type = value.Type!;
        }
        if (!type.IsArray || type.ComponentType is not { } element)
            throw new InvalidOperationException("Expected a one-dimensional array with a known element type.");
        var array = value.AsArray();
        if (array.Rank != 1 || array.GetLowerBound(0) != 0 || type.Name != (element.Name + "[]"))
            throw new NotSupportedException("Only zero-based one-dimensional arrays are supported.");
        if (CanonicalTypeName(element.Name ?? "") != CanonicalTypeName(step.ElementType!) ||
            step.ElementModule is { } expectedModule && !string.Equals(Path.GetFileName(element.Module?.Name), expectedModule, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The collection element type or module changed.");
        int length = count ?? array.Length;
        if (length < 0 || length > array.Length) throw new InvalidOperationException("The collection's logical count is invalid.");
        return new(array, length, element);
    }
    private static Cursor Element(Collection collection, int index)
    {
        if (index < 0 || index >= collection.Count) throw new InvalidOperationException($"Collection slot {index} is outside the current count {collection.Count}.");
        ulong address = collection.Array.Type.GetArrayElementAddress(collection.Array.Address, index);
        if (address == 0) throw new InvalidOperationException("The array element has no readable storage.");
        var type = collection.ElementType;
        return new(address, type, type.ElementType, collection.Array.Type.ComponentSize, type.IsObjectReference, false, "slot " + index);
    }
    private static string? ReadKey(IManagedTargetReader memory, ClrRuntime runtime, Cursor element, ManagedCollectionKey key, Action check)
    {
        check();
        var field = ResolveStep(memory, runtime, element, key.Field, check);
        if (!key.IsString)
        {
            var recipe = ManagedCollectionValidation.KeyRecipe(key);
            RequireLeafType(field, recipe);
            return ReadValue(memory, field.Address, recipe);
        }
        ulong pointer = ReadPointer(memory, field.Address);
        if (pointer == 0) return null;
        var text = ReadObject(memory, runtime, field, pointer);
        if (text.Type?.IsString != true) throw new InvalidOperationException("The key field changed from a string.");
        string result = text.AsString(ManagedCollectionValidation.MaximumKeyLength + 1) ?? throw new IOException("The string key could not be read.");
        if (result.Length > ManagedCollectionValidation.MaximumKeyLength) throw new InvalidOperationException("The string key exceeds 256 characters; truncated keys cannot identify an item.");
        return result;
    }
    private static int FindKey(IManagedTargetReader memory, ClrRuntime runtime, Collection collection, ManagedCollectionKey key, Action check)
    {
        if (collection.Count > ManagedCollectionValidation.MaximumKeyElements)
            throw new InvalidOperationException("Unique-key selection is limited to 1,024 items. Use an explicit slot for larger collections.");
        var timer = Stopwatch.StartNew(); int selected = -1;
        string expected = key.IsString ? key.Value : ManagedFieldValidation.NormalizeValue(ManagedCollectionValidation.KeyRecipe(key), key.Value);
        for (int index = 0; index < collection.Count; index++)
        {
            CheckBudget(timer, check);
            var element = Element(collection, index);
            if (element.IsReference && ReadPointer(memory, element.Address) == 0) continue;
            string? value = ReadKey(memory, runtime, element, key, check);
            if (!string.Equals(value, expected, StringComparison.Ordinal)) continue;
            if (selected >= 0) throw new InvalidOperationException("The selected collection key matches multiple items. No value was written.");
            selected = index;
        }
        CheckBudget(timer, check);
        if (selected < 0) throw new InvalidOperationException("No current collection item matches the saved key.");
        return selected;
    }
    private static void CheckBudget(Stopwatch timer, Action check)
    {
        check();
        if (timer.Elapsed > TimeSpan.FromSeconds(2)) throw new TimeoutException("Collection inspection exceeded two seconds. No incomplete selection was used.");
    }

    public static ManagedCollectionResult Browse(MemorySession session, ManagedCollectionRequest request, CancellationToken cancellation = default)
    {
        ManagedCollectionValidation.ValidateBrowse(request);
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "TrainerStudio.TrainerWorker", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Collection inspection must run inside the disposable trainer worker.");
        Guid identity = session.Id;
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        _ = process.Handle;
        var resolver = session.PointerSize == 4 ? X86ManagedResolver.Ready() : null;
        Check();
        return NativeStoppedProcess.Run(session.ProcessId, () => session.WithWriteTransaction(() =>
        {
            Check();
            RequireSameProcess(process, started, session.ExecutablePath);
            var page = resolver is null
                ? BrowseCore(session.ProcessId, request, _ => new SessionTargetReader(session, identity), Check)
                : X86ManagedResolver.Browse(resolver, new(session.ProcessId, started, session.ExecutablePath, request));
            Check();
            return page with { SessionId = identity };
        }));
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!session.IsAlive || request.SessionId is { } expected && expected != identity)
                throw new InvalidOperationException("The collection inspection belongs to an ended attachment.");
        }
    }

    /// <summary>Reads one page of a collection while the caller holds the target stopped. The caller sets the session.</summary>
    internal static ManagedCollectionResult BrowseCore(int processId, ManagedCollectionRequest request,
        Func<DataTarget, IManagedTargetReader> memoryFor, Action check)
    {
        int selectorIndex = request.Recipe.FieldPath.FindIndex(step => step.Kind != ManagedFieldStepKind.Field);
        using var data = DataTarget.AttachToProcess(processId, suspend: false);
        using var runtime = CreateRuntime(data);
        var memory = memoryFor(data);
        var modules = runtime.EnumerateModules().Where(module => string.Equals(Path.GetFileName(module.Name), request.Recipe.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (modules.Length != 1) throw new InvalidOperationException("The collection root module is missing or ambiguous.");
        var module = modules[0];
        var type = module.GetTypeByName(request.Recipe.TypeName) ?? throw new InvalidOperationException("The collection root type is not loaded.");
        var roots = type.StaticFields.Where(field => field.Name == request.Recipe.StaticField && field.ContainingType.Name == request.Recipe.TypeName).ToArray();
        if (roots.Length != 1 || !roots[0].IsInitialized(module.AppDomain)) throw new InvalidOperationException("The collection root is unavailable or uninitialized.");
        var root = roots[0]; RequireDeclaredType(root, request.Recipe.StaticFieldType);
        ulong address = root.GetAddress(module.AppDomain);
        if (address == 0) throw new InvalidOperationException("The collection root has no storage.");
        var cursor = FromField(root, address, false);
        foreach (var step in request.Recipe.FieldPath.Take(selectorIndex)) cursor = ResolveStep(memory, runtime, cursor, step, check);
        var collection = OpenCollection(memory, runtime, cursor, request.Recipe.FieldPath[selectorIndex]);
        if (request.Recipe.InspectObjectsOnly && (collection.ElementType.IsPrimitive || collection.ElementType.IsEnum || collection.ElementType.IsString || collection.ElementType.IsArray))
            throw new ArgumentException("Choose a collection of managed objects or structs to inspect.");
        var rows = new List<ManagedCollectionItem>(); var timer = Stopwatch.StartNew();
        int end = (int)Math.Min(collection.Count, (long)request.Offset + request.Count);
        for (int index = request.Offset; index < end; index++)
        {
            CheckBudget(timer, check);
            string runtimeType = collection.ElementType.Name ?? "";
            string? key = null;
            try
            {
                var element = Element(collection, index);
                ClrObject? instance = null;
                if (element.IsReference)
                {
                    ulong pointer = ReadPointer(memory, element.Address);
                    if (pointer == 0)
                    { rows.Add(new(index, runtimeType, null, null, IsNull: true)); continue; }
                    instance = ReadObject(memory, runtime, element, pointer);
                    runtimeType = instance.Value.Type!.Name ?? "";
                }
                key = request.Key is null ? null : ReadKey(memory, runtime, element, request.Key, check);
                if (request.FieldOffset is int fieldOffset)
                {
                    if (key != request.ExpectedKey) throw new InvalidOperationException("The item at this slot changed. Browse the collection again.");
                    var fields = InspectInstanceFields(memory, runtime, instance?.Type ?? collection.ElementType,
                        instance?.Address ?? element.Address, !element.IsReference, fieldOffset, () => CheckBudget(timer, check));
                    rows.Add(new(index, runtimeType, null, key) { Fields = fields });
                    continue;
                }
                if (request.Recipe.InspectObjectsOnly) { rows.Add(new(index, runtimeType, null, key)); continue; }
                var leaf = element;
                foreach (var step in request.Recipe.FieldPath.Skip(selectorIndex + 1)) leaf = ResolveStep(memory, runtime, leaf, step, check);
                RequireLeafType(leaf, request.Recipe);
                rows.Add(new(index, runtimeType, ReadValue(memory, leaf.Address, request.Recipe), key));
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or ArgumentException or FormatException or System.ComponentModel.Win32Exception)
            { rows.Add(new(index, runtimeType, null, key, Error: ex.Message)); }
        }
        CheckBudget(timer, check);
        return new ManagedCollectionResult(collection.Count, request.Offset, rows, Guid.Empty, PathName(request.Recipe));
    }
}
