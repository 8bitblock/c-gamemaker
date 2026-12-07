using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

/// <summary>Executes catalogued signatures only on the dispatcher-owned game thread.</summary>
public sealed partial class RuntimeReflectionEngine
{
    internal const int MaximumCatalogs = 1024, MaximumCatalogMemberReferences = 1000000;
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private readonly Dictionary<string, RuntimeBindingCatalog> catalogs;
    private readonly Dictionary<string, RuntimeMemberDescriptor> members;
    private readonly Dictionary<string, HashSet<string>> catalogMembers;
    private readonly Dictionary<string, HandleEntry> handles = new Dictionary<string, HandleEntry>(StringComparer.Ordinal);
    private readonly Func<IEnumerable<Assembly>> assemblies;
    private readonly Action<RuntimeMemberRequest>? validateGameContext;
    private readonly string session = Guid.NewGuid().ToString("N");
    private int mainThread;
    private static readonly Dictionary<string, string[]> StructFields = new Dictionary<string, string[]>
    {
        ["UnityEngine.Vector2"] = new[] { "x", "y" }, ["UnityEngine.Vector3"] = new[] { "x", "y", "z" },
        ["UnityEngine.Vector4"] = new[] { "x", "y", "z", "w" }, ["UnityEngine.Quaternion"] = new[] { "x", "y", "z", "w" },
        ["UnityEngine.Color"] = new[] { "r", "g", "b", "a" },
        ["Microsoft.Xna.Framework.Vector2"] = new[] { "X", "Y" }, ["Microsoft.Xna.Framework.Vector3"] = new[] { "X", "Y", "Z" }
    };

    public RuntimeReflectionEngine(IEnumerable<RuntimeBindingCatalog> catalogs, Func<IEnumerable<Assembly>>? assemblies = null, Action<RuntimeMemberRequest>? validateGameContext = null,
        IRuntimeMethodHooks? methodHooks = null)
    {
        this.catalogs = catalogs.ToDictionary(item => item.BindingId, StringComparer.OrdinalIgnoreCase);
        foreach (var catalog in this.catalogs.Values) { HelperRuntimeValidation.Validate(catalog); policies[catalog.BindingId] = CatalogPolicy.From(catalog); }
        members = this.catalogs.Values.SelectMany(catalog => catalog.Members).GroupBy(member => member.Id).ToDictionary(group => group.Key, group => group.First());
        catalogMembers = this.catalogs.Values.ToDictionary(catalog => catalog.BindingId, catalog => new HashSet<string>(catalog.Members.Select(member => member.Id), StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        this.assemblies = assemblies ?? (() => AppDomain.CurrentDomain.GetAssemblies());
        this.validateGameContext = validateGameContext;
        this.methodHooks = methodHooks;
    }
    internal string[] BindingIds => catalogs.Keys.ToArray();

    // The server serializes this commit with Pump. Validation finishes before any live index changes.
    internal void AddCatalogs(IEnumerable<RuntimeBindingCatalog> additions)
    {
        var incoming = additions.ToArray();
        foreach (var catalog in incoming) HelperRuntimeValidation.Validate(catalog);
        var fresh = incoming.Where(catalog => !catalogs.ContainsKey(catalog.BindingId))
            .GroupBy(catalog => catalog.BindingId, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        if (catalogs.Count + fresh.Length > MaximumCatalogs ||
            catalogs.Values.Sum(catalog => (long)catalog.Members.Count) + fresh.Sum(catalog => (long)catalog.Members.Count) > MaximumCatalogMemberReferences)
            throw new InvalidOperationException("The runtime binding catalog limit was reached. Restart the game before loading more trainers.");
        var prepared = fresh.Select(catalog => new
        {
            Catalog = catalog, Policy = CatalogPolicy.From(catalog),
            Members = new HashSet<string>(catalog.Members.Select(member => member.Id), StringComparer.Ordinal)
        }).ToArray();
        foreach (var item in prepared)
        {
            catalogs.Add(item.Catalog.BindingId, item.Catalog);
            policies.Add(item.Catalog.BindingId, item.Policy);
            catalogMembers.Add(item.Catalog.BindingId, item.Members);
            foreach (var member in item.Catalog.Members) if (!members.ContainsKey(member.Id)) members.Add(member.Id, member);
        }
    }
    public void BindCurrentThread()
    {
        int current = Thread.CurrentThread.ManagedThreadId;
        if (Interlocked.CompareExchange(ref mainThread, current, 0) != 0 && mainThread != current) throw new InvalidOperationException("Helper runtime dispatch moved away from the game update thread.");
    }
    public RuntimeMemberResult Execute(Guid lease, RuntimeMemberRequest request, Action check)
    {
        if (mainThread == 0 || Thread.CurrentThread.ManagedThreadId != mainThread) throw new InvalidOperationException("Helper operations require the game update thread.");
        check(); HelperRuntimeValidation.Validate(request);
        if (!catalogs.TryGetValue(request.BindingId, out var catalog)) throw new InvalidOperationException("This runtime has no matching helper binding. Run Runtime setup again.");
        policy = policies[catalog.BindingId];
        if (request.Operation == RuntimeMemberOperation.ValidateBindings) return ValidateBindings(catalog, check);
        ExpireHandles();
        if (request.Operation == RuntimeMemberOperation.ReleaseHandles)
        {
            ReleaseLease(lease);
            return Success("Released this script's object handles.");
        }
        if (request.Operation is RuntimeMemberOperation.RefreshAfterMethods or RuntimeMemberOperation.ClearAfterMethods)
            return UpdatePersistentLifetime(lease, catalog, request, check);
        if (request.Operation == RuntimeMemberOperation.ClearAfterMethod) return ClearPersistent(catalog, request, check);
        validateGameContext?.Invoke(request);
        if (request.Operation == RuntimeMemberOperation.Describe) return Success("Runtime ready; game-thread dispatcher and exact binding are active.");
        object? target = ResolveTarget(catalog, lease, request.Target, check);
        if (request.Operation == RuntimeMemberOperation.ResolveObject) return Success("Target resolved.", Encode(lease, target, target?.GetType() ?? typeof(object)));
        if (request.Operation == RuntimeMemberOperation.BrowseCollection)
        {
            if (target is null) throw new InvalidOperationException("The collection is null or unavailable.");
            if (policy.Extended && !(target is Array) && !IsProjectedCollection(target.GetType())) return BrowseSequence(lease, target, request, check);
            int total = CollectionCount(target); var result = Success("Collection page read."); result.Total = total;
            for (int i = request.Offset; i < total && result.Items.Count < request.Count; i++) { check(); result.Items.Add(Encode(lease, CollectionItem(target, i), ElementType(target.GetType()))); }
            result.HasMore = request.Offset + result.Items.Count < total; return result;
        }
        if (request.Operation == RuntimeMemberOperation.WriteCollectionItem)
        {
            if (target is null) throw new InvalidOperationException("The collection is null or unavailable.");
            if (request.Arguments.Count != 1) throw new ArgumentException("Writing a collection item requires exactly one value.");
            if (policy.Extended && !(target is Array) && !IsProjectedCollection(target.GetType())) return WriteSequenceItem(lease, target, request, check);
            if (request.Offset >= CollectionCount(target)) throw new IndexOutOfRangeException("The collection slot is unavailable.");
            Type element = ElementType(target.GetType()); object? value = Decode(lease, request.Arguments[0], element);
            check(); WriteCollectionItem(target, request.Offset, value);
            return Success("Collection item written and read back.", Encode(lease, CollectionItem(target, request.Offset), element));
        }
        var descriptor = RequireMember(catalog, request.MemberId);
        if (descriptor.Module == IntrinsicModule) return ExecuteIntrinsic(lease, request, descriptor, target, check);
        var type = FindType(descriptor);
        if (!descriptor.IsStatic && (target is null || !type.IsInstanceOfType(target))) throw new InvalidOperationException("The target is null, expired, or has a different runtime type.");
        if (descriptor.IsStatic && target is not null && request.Operation != RuntimeMemberOperation.SetAfterMethod)
            throw new ArgumentException("A static member does not accept an object target.");
        check();
        if (request.Operation == RuntimeMemberOperation.SetAfterMethod) return SetPersistent(lease, catalog, request, descriptor, type, target, check);
        if (request.Operation is RuntimeMemberOperation.ReadField or RuntimeMemberOperation.WriteField)
        {
            if (descriptor.Kind != RuntimeMemberKind.Field) throw new ArgumentException("This binding is not a field.");
            var field = ResolveField(type, descriptor, catalog.Runtime);
            if (request.Operation == RuntimeMemberOperation.ReadField)
            {
                if (request.Arguments.Count != 0) throw new ArgumentException("Reading a field takes no arguments.");
                return Success("Field read.", Encode(lease, field.Read(target), field.Type));
            }
            if (descriptor.IsReadOnly || field.ReadOnly) throw new InvalidOperationException("The field is readonly.");
            // A struct value held by handle is the script's own copy: its fields can change, and assigning the
            // handle back to the owning field applies them. A copy reached through a field path would be discarded.
            if (target is not null && target.GetType().IsValueType && !(policy.Extended && request.Target is { Handle.Length: > 0, Path.Count: 0 }))
                throw new InvalidOperationException("Set the enclosing value-struct field; a boxed struct cannot update its original owner.");
            if (request.Arguments.Count != 1) throw new ArgumentException("Writing a field needs exactly one value.");
            object? value = Decode(lease, request.Arguments[0], field.Type); check(); field.Write(target, value);
            return Success("Field written and read back.", Encode(lease, field.Read(target), field.Type));
        }
        if (request.Operation != RuntimeMemberOperation.InvokeMethod || descriptor.Kind != RuntimeMemberKind.Method) throw new ArgumentException("This binding is not an invocable method.");
        if (policy.Extended && descriptor.Name == ConstructorName) return Construct(lease, request, descriptor, type, catalog.Runtime, check);
        var method = ResolveMethod(type, descriptor, catalog.Runtime);
        var parameters = method.GetParameters();
        if (request.Arguments.Count != parameters.Length) throw new ArgumentException("Method argument count does not match the exact signature.");
        var arguments = parameters.Select((parameter, index) => DecodeParameter(lease, request.Arguments[index], parameter)).ToArray(); check();
        try
        {
            var completed = Success("Method completed.", method.ReturnType == typeof(void) ? InvokeVoid(method, target, arguments) : Encode(lease, method.Invoke(target, arguments), method.ReturnType));
            AppendByReferenceResults(lease, completed, parameters, arguments);
            return completed;
        }
        catch (TargetInvocationException error) { throw new InvalidOperationException((error.InnerException ?? error).Message + " The method may have partially changed the game; no retry or rollback was made."); }
    }
    private static RuntimeValue InvokeVoid(MethodInfo method, object? target, object?[] arguments) { method.Invoke(target, arguments); return new RuntimeValue { TypeName = "System.Void", IsNull = true }; }
    // Resolve descriptors only. No target path, property getter, game method, or constructor runs here.
    private RuntimeMemberResult ValidateBindings(RuntimeBindingCatalog catalog, Action check)
    {
        foreach (var descriptor in catalog.Members)
        {
            check();
            if (descriptor.Module == IntrinsicModule)
            {
                if (descriptor.DeclaringType == FlatStructMarkerType && descriptor.ParameterTypes.Count == 1)
                {
                    var type = FindType(new RuntimeMemberDescriptor { Module = descriptor.ParameterTypes[0], DeclaringType = descriptor.Name });
                    if (!type.IsValueType || PassedByValue(type) is null) throw new NotSupportedException("The value struct layout changed: " + descriptor.Name);
                }
                continue;
            }
            var owner = FindType(descriptor);
            if (descriptor.Kind == RuntimeMemberKind.Field)
            {
                var field = ResolveField(owner, descriptor, catalog.Runtime);
                if (field.ReadOnly != descriptor.IsReadOnly) throw new InvalidOperationException("The field's readonly contract changed: " + descriptor.DeclaringType + "." + descriptor.Name);
            }
            else if (policy.Extended && descriptor.Name == ConstructorName)
            {
                if (!descriptor.IsStatic || descriptor.ValueType != descriptor.DeclaringType) throw new ArgumentException("The constructor binding is invalid.");
                RequireConstructible(owner);
                var matches = owner.GetConstructors(Hierarchy | BindingFlags.Instance).Where(candidate =>
                    candidate.GetParameters().Select(parameter => TypeName(parameter.ParameterType)).SequenceEqual(descriptor.ParameterTypes) &&
                    (catalog.Runtime == HelperRuntimeKind.UnityIl2Cpp || descriptor.MetadataToken == 0 || candidate.MetadataToken == descriptor.MetadataToken)).ToArray();
                if (matches.Length != 1 || matches[0].GetParameters().Any(parameter => !SupportedExtendedParameter(parameter.ParameterType)))
                    throw new MissingMethodException("The exact constructor signature is missing, ambiguous, or unsupported: " + descriptor.DeclaringType);
            }
            else _ = ResolveMethod(owner, descriptor, catalog.Runtime);
        }
        return Success("All required binding signatures were verified without running game code.");
    }
    private object? ResolveTarget(RuntimeBindingCatalog catalog, Guid lease, RuntimeTarget? target, Action check)
    {
        if (target is null) return null;
        object? current = target.Handle.Length != 0 ? GetHandle(lease, target.Handle) : null;
        for (int stepIndex = 0; stepIndex < target.Path.Count; stepIndex++)
        {
            check();
            var step = target.Path[stepIndex];
            if (step.IndexMemberId.Length != 0)
            {
                var indexMember = RequireMember(catalog, step.IndexMemberId);
                if (!indexMember.IsStatic || indexMember.Kind != RuntimeMemberKind.Field || indexMember.ValueType != "System.Int32") throw new ArgumentException("The current collection index must be a declared static Int32 field.");
                int slot = (int)ResolveField(FindType(indexMember), indexMember, catalog.Runtime).Read(null)!;
                if (current is null || slot < 0 || slot >= CollectionCount(current)) throw new IndexOutOfRangeException("The current player slot is unavailable.");
                current = CollectionItem(current, slot); continue;
            }
            if (step.KeyMemberId.Length != 0)
            {
                if (current is null) throw new InvalidOperationException("The collection is null.");
                int count = CollectionCount(current); if (count > 1024) throw new InvalidOperationException("Key selection is limited to collections of at most 1024 elements.");
                var keyMember = RequireMember(catalog, step.KeyMemberId);
                if (keyMember.IsStatic || keyMember.Kind != RuntimeMemberKind.Field) throw new ArgumentException("A key must be an instance field.");
                var keyType = FindType(keyMember); var keyField = ResolveField(keyType, keyMember, catalog.Runtime);
                if (keyField.Type != typeof(string) && !keyField.Type.IsEnum && (!Scalar(keyField.Type) || keyField.Type == typeof(bool) || keyField.Type == typeof(float) || keyField.Type == typeof(double))) throw new ArgumentException("Use an integer, enum or string key field.");
                object? wanted = Decode(lease, step.KeyValue!, keyField.Type), selected = null; int matches = 0;
                for (int i = 0; i < count; i++) { check(); object? item = CollectionItem(current, i); if (item is not null && keyType.IsInstanceOfType(item) && Equals(keyField.Read(item), wanted)) { selected = item; matches++; } }
                if (matches != 1) throw new InvalidOperationException("Collection key is missing or ambiguous; exactly one match is required.");
                current = selected; continue;
            }
            if (step.Index is int index)
            {
                if (current is null || index >= CollectionCount(current)) throw new IndexOutOfRangeException("The collection slot is unavailable.");
                current = CollectionItem(current, index); continue;
            }
            var member = RequireMember(catalog, step.MemberId);
            if (member.Kind != RuntimeMemberKind.Field) throw new ArgumentException("Automatic target paths may only read fields; methods require an explicit invocation.");
            var type = FindType(member);
            if (!member.IsStatic && (current is null || !type.IsInstanceOfType(current))) throw new InvalidOperationException("A target path contains a null or incompatible object.");
            if (member.IsStatic && (stepIndex != 0 || target.Handle.Length != 0)) throw new ArgumentException("Only the first path step may be static.");
            current = ResolveField(type, member, catalog.Runtime).Read(current);
        }
        return current;
    }
    private RuntimeMemberDescriptor RequireMember(RuntimeBindingCatalog catalog, string id)
    {
        if (!members.TryGetValue(id, out var member) || !catalogMembers[catalog.BindingId].Contains(id)) throw new InvalidOperationException("The member is not declared by this binding catalog."); return member;
    }
    private Type FindType(RuntimeMemberDescriptor descriptor)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(descriptor.Module);
        var matches = assemblies().Where(assembly => assembly.GetName().Name == stem).Select(assembly => assembly.GetType(descriptor.DeclaringType, false)).Where(type => type is not null).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("The declaring module/type is missing or ambiguous: " + descriptor.DeclaringType); return matches[0]!;
    }
    private static FieldAccess ResolveField(Type type, RuntimeMemberDescriptor member, HelperRuntimeKind runtime)
    {
        var field = type.GetField(member.Name, Declared);
        if (field is not null)
        {
            if (field.IsStatic != member.IsStatic || TypeName(field.FieldType) != member.ValueType || field.IsLiteral || field.GetCustomAttributes(typeof(ThreadStaticAttribute), false).Length != 0 || runtime != HelperRuntimeKind.UnityIl2Cpp && member.MetadataToken != 0 && field.MetadataToken != member.MetadataToken)
                throw new InvalidOperationException("The field's current signature no longer matches the helper.");
            return new FieldAccess(field.FieldType, field.IsInitOnly, field.GetValue, field.SetValue);
        }
        var marker = type.GetField("NativeFieldInfoPtr_" + member.Name, Declared);
        var property = runtime == HelperRuntimeKind.UnityIl2Cpp && marker?.FieldType == typeof(IntPtr) ? type.GetProperty(member.Name, Declared) : null;
        var getter = property?.GetGetMethod(true);
        if (property is null || getter is null || getter.IsStatic != member.IsStatic || TypeName(property.PropertyType) != member.ValueType || property.GetIndexParameters().Length != 0) throw new MissingFieldException(type.FullName, member.Name);
        return new FieldAccess(property.PropertyType, property.GetSetMethod(true) is null, owner => property.GetValue(owner, null), (owner, value) => property.SetValue(owner, value, null));
    }
    private MethodInfo ResolveMethod(Type type, RuntimeMemberDescriptor member, HelperRuntimeKind runtime)
    {
        var matches = type.GetMethods(Declared).Where(method => method.Name == member.Name && method.IsStatic == member.IsStatic && !method.IsGenericMethod && !method.ContainsGenericParameters && TypeName(method.ReturnType) == member.ValueType && method.GetParameters().Select(parameter => TypeName(parameter.ParameterType)).SequenceEqual(member.ParameterTypes) && (runtime == HelperRuntimeKind.UnityIl2Cpp || member.MetadataToken == 0 || method.MetadataToken == member.MetadataToken)).ToArray();
        if (matches.Length != 1) throw new MissingMethodException("The exact method signature is missing or ambiguous: " + member.DeclaringType + "." + member.Name);
        var method = matches[0];
        if (method.GetCustomAttributesData().Any(attribute => attribute.AttributeType.FullName is
                "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute") ||
            TypeName(method.ReturnType) == "UnityEngine.Coroutine" || TypeName(method.ReturnType).StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal))
            throw new NotSupportedException("Asynchronous and coroutine methods are not supported.");
        if (method.ReturnType.IsByRef || method.ReturnType.IsPointer || typeof(System.Threading.Tasks.Task).IsAssignableFrom(method.ReturnType) || typeof(IEnumerator).IsAssignableFrom(method.ReturnType)) throw new NotSupportedException("This method uses an unsupported asynchronous, pointer, byref, or delegate signature.");
        // Extended catalogs pass ref/out values back with the result and accept existing delegate objects.
        // Pointers and nested by-reference types have no value a script could supply.
        if (method.GetParameters().Any(parameter => policy.Extended ? !SupportedExtendedParameter(parameter.ParameterType) :
            parameter.IsOut || parameter.ParameterType.IsByRef || parameter.ParameterType.IsPointer || typeof(Delegate).IsAssignableFrom(parameter.ParameterType))) throw new NotSupportedException("This method uses an unsupported asynchronous, pointer, byref, or delegate signature.");
        return method;
    }
    private RuntimeValue Encode(Guid lease, object? value, Type type)
    {
        // A boxed Nullable<T> is either null or a boxed T.
        type = Nullable.GetUnderlyingType(type) ?? type;
        var result = new RuntimeValue { TypeName = TypeName(type), IsNull = value is null }; if (value is null) return result;
        if (type == typeof(string)) { result.Text = (string)value; if (result.Text.Length > 4096) throw new InvalidOperationException("The string exceeds the 4096-character runtime value limit."); return result; }
        if (type.IsEnum) { result.Text = Convert.ToString(Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)!; return result; }
        if (Scalar(type)) { result.Text = value is bool flag ? (flag ? "true" : "false") : Convert.ToString(value, CultureInfo.InvariantCulture)!; return result; }
        if (WideScalarText(value, type) is { } wide) { result.Text = wide; return result; }
        if (StructFields.TryGetValue(result.TypeName, out var fields) && type.IsValueType)
        {
            foreach (string name in fields) { var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance) ?? throw new NotSupportedException("The value struct layout changed."); if (field.FieldType != typeof(float)) throw new NotSupportedException("The value struct layout changed."); result.Components.Add(name, ((float)field.GetValue(value)!).ToString("R", CultureInfo.InvariantCulture)); } return result;
        }
        if (type.IsValueType && PassedByValue(type) is { } flat)
        {
            foreach (var field in flat) { object part = field.GetValue(value)!; result.Components.Add(field.Name, part is bool flag ? (flag ? "true" : "false") : part is float single ? single.ToString("R", CultureInfo.InvariantCulture) : part is double number ? number.ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(part, CultureInfo.InvariantCulture)!); }
            return result;
        }
        // Extended catalogs lease any other struct as a boxed copy with its own fields and methods.
        if (type.IsValueType && !policy.Extended) throw new NotSupportedException("This value struct is not supported by the helper runtime: " + result.TypeName);
        if (handles.Count >= MaximumHandles) throw new InvalidOperationException("This runtime has reached its object handle limit. Finish or stop the script to release its handles.");
        string id = session + ":" + Guid.NewGuid().ToString("N"); handles[id] = new HandleEntry(lease, value, DateTime.UtcNow.AddMinutes(2)); result.Handle = id; return result;
    }
    private object? Decode(Guid lease, RuntimeValue value, Type type)
    {
        HelperRuntimeValidation.Validate(value);
        var nullable = Nullable.GetUnderlyingType(type);
        if (value.IsNull) { if (type.IsValueType && nullable is null) throw new ArgumentException("A value type cannot be null."); return null; }
        if (value.Handle.Length != 0) { object target = GetHandle(lease, value.Handle); if (!type.IsInstanceOfType(target)) throw new ArgumentException("The object argument has a different runtime type."); return target; }
        if (value.TypeName.Length != 0 && value.TypeName != TypeName(type) && (nullable is null || value.TypeName != TypeName(nullable))) throw new ArgumentException("The runtime argument type differs from the exact signature.");
        type = nullable ?? type;
        if (type == typeof(string)) return value.Text;
        if (type.IsEnum) return Enum.ToObject(type, Convert.ChangeType(value.Text, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture));
        if (Scalar(type)) { object scalar = Convert.ChangeType(value.Text, type, CultureInfo.InvariantCulture); if (scalar is float single && (float.IsNaN(single) || float.IsInfinity(single)) || scalar is double number && (double.IsNaN(number) || double.IsInfinity(number))) throw new ArgumentException("Use a finite numeric argument."); return scalar; }
        if (WideScalar(value.Text, type) is { } wide) return wide;
        if (StructFields.TryGetValue(TypeName(type), out var fields) && type.IsValueType)
        {
            if (value.Components.Count != fields.Length || fields.Any(field => !value.Components.ContainsKey(field))) throw new ArgumentException("The value struct requires its exact components.");
            object structure = Activator.CreateInstance(type)!;
            foreach (string name in fields) { var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance) ?? throw new NotSupportedException("The value struct layout changed."); float number = float.Parse(value.Components[name], CultureInfo.InvariantCulture); if (field.FieldType != typeof(float) || float.IsNaN(number) || float.IsInfinity(number)) throw new ArgumentException("Invalid value-struct component."); field.SetValue(structure, number); } return structure;
        }
        if (type.IsValueType && PassedByValue(type) is { } flat)
        {
            if (value.Components.Count != flat.Length || flat.Any(field => !value.Components.ContainsKey(field.Name))) throw new ArgumentException("The value struct requires its exact components.");
            object structure = Activator.CreateInstance(type)!;
            foreach (var field in flat)
            {
                object part = Convert.ChangeType(value.Components[field.Name], field.FieldType, CultureInfo.InvariantCulture);
                if (part is float single && (float.IsNaN(single) || float.IsInfinity(single)) || part is double number && (double.IsNaN(number) || double.IsInfinity(number))) throw new ArgumentException("Invalid value-struct component.");
                field.SetValue(structure, part);
            }
            return structure;
        }
        throw new NotSupportedException("Pass an existing generated object reference for this parameter; constructing arbitrary game objects is unsupported.");
    }
    private object GetHandle(Guid lease, string id)
    {
        if (!handles.TryGetValue(id, out var entry) || entry.Lease != lease || entry.Expires <= DateTime.UtcNow) throw new InvalidOperationException("The object handle expired or belongs to another script/runtime session.");
        entry.Expires = DateTime.UtcNow.AddMinutes(2); return entry.Value;
    }
    internal void ReleaseLease(Guid lease)
    {
        if (mainThread == 0 || Thread.CurrentThread.ManagedThreadId != mainThread) throw new InvalidOperationException("Object handle cleanup requires the game update thread.");
        foreach (string key in handles.Where(pair => pair.Value.Lease == lease).Select(pair => pair.Key).ToArray()) handles.Remove(key);
    }
    private void ExpireHandles() { foreach (string key in handles.Where(pair => pair.Value.Expires <= DateTime.UtcNow).Select(pair => pair.Key).ToArray()) handles.Remove(key); }
    public void CleanupExpiredHandles() { if (mainThread == Thread.CurrentThread.ManagedThreadId) { ExpireHandles(); ExpirePersistentRules(); } }
    public static string TypeName(Type type)
    {
        if (type.IsArray) return TypeName(type.GetElementType()!) + "[]";
        if (type.IsByRef) return TypeName(type.GetElementType()!) + "&";
        if (type.IsPointer) return TypeName(type.GetElementType()!) + "*";
        string name = (type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName) ?? type.Name;
        if (name.StartsWith("Il2CppSystem.", StringComparison.Ordinal)) name = "System." + name.Substring("Il2CppSystem.".Length);
        if (name.StartsWith("Il2CppInterop.Runtime.InteropTypes.Arrays.Il2Cpp", StringComparison.Ordinal) && type.IsGenericType) return TypeName(type.GetGenericArguments()[0]) + "[]";
        return type.IsGenericType ? name + "<" + string.Join(",", type.GetGenericArguments().Select(TypeName)) + ">" : name;
    }
    // Matches the helper generator: one to four numeric or Boolean instance fields, addressed by name.
    private static FieldInfo[]? FlatFields(Type type)
    {
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return fields.Length is >= 1 and <= 4 && fields.All(field => Scalar(field.FieldType) && field.Name.Length <= 32) ? fields : null;
    }
    private static bool Scalar(Type type) => type == typeof(bool) || type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort) || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) || type == typeof(float) || type == typeof(double);
    private static bool IsProjectedCollection(Type type) => TypeName(type).StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal) || Ancestors(type).Any(parent => (parent.FullName ?? "").StartsWith("Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase", StringComparison.Ordinal));
    private static IEnumerable<Type> Ancestors(Type type) { for (Type? current = type; current is not null; current = current.BaseType) yield return current; }
    private static int CollectionCount(object collection)
    {
        if (collection is Array array) { if (array.Rank != 1) throw new NotSupportedException("Only one-dimensional arrays are supported."); return array.Length; }
        if (!IsProjectedCollection(collection.GetType())) throw new NotSupportedException("Only one-dimensional arrays and List<T> collections are supported.");
        if (collection is IList list) return list.Count;
        var property = collection.GetType().GetProperty("Count") ?? collection.GetType().GetProperty("Length") ?? throw new NotSupportedException("The projected collection has no supported size accessor."); return checked(Convert.ToInt32(property.GetValue(collection, null), CultureInfo.InvariantCulture));
    }
    private static object? CollectionItem(object collection, int index)
    {
        if (collection is Array array) return array.GetValue(index);
        if (collection is IList list) return list[index];
        if (!IsProjectedCollection(collection.GetType())) throw new NotSupportedException("Unsupported collection type.");
        return (collection.GetType().GetProperty("Item") ?? throw new NotSupportedException("The projected collection has no index accessor.")).GetValue(collection, new object[] { index });
    }
    private static void WriteCollectionItem(object collection, int index, object? value)
    {
        if (collection is Array array) { array.SetValue(value, index); return; }
        if (!IsProjectedCollection(collection.GetType())) throw new NotSupportedException("Only one-dimensional arrays and List<T> collections are supported.");
        if (collection is IList list) { if (list.IsReadOnly) throw new InvalidOperationException("This collection is readonly."); list[index] = value; return; }
        var item = collection.GetType().GetProperty("Item") ?? throw new NotSupportedException("The projected collection has no index accessor.");
        if (item.GetSetMethod() is null) throw new InvalidOperationException("This collection is readonly.");
        item.SetValue(collection, value, new object[] { index });
    }
    private static Type ElementType(Type type) => type.IsArray ? type.GetElementType()! : Ancestors(type).First(parent => parent.IsGenericType).GetGenericArguments()[0];
    private RuntimeMemberResult Success(string message, RuntimeValue? value = null) => new RuntimeMemberResult { Success = true, Message = message, Value = value, RuntimeSession = session };
    private sealed class HandleEntry { internal readonly Guid Lease; internal readonly object Value; internal DateTime Expires; internal HandleEntry(Guid lease, object value, DateTime expires) { Lease = lease; Value = value; Expires = expires; } }
    private sealed class FieldAccess { internal readonly Type Type; internal readonly bool ReadOnly; internal readonly Func<object?, object?> Read; internal readonly Action<object?, object?> Write; internal FieldAccess(Type type, bool readOnly, Func<object?, object?> read, Action<object?, object?> write) { Type = type; ReadOnly = readOnly; Read = read; Write = write; } }
}
