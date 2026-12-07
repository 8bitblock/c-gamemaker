using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

// Extended catalogs are the ones a current helper generator writes: they contain runtime entries in the
// TrainerStudio.Runtime module. Catalogs without them keep the original behaviour exactly, so helpers
// generated earlier bind and behave as before against this runtime.
public sealed partial class RuntimeReflectionEngine
{
    public const string IntrinsicModule = "TrainerStudio.Runtime";
    public const string IntrinsicType = "TrainerStudio.Runtime.Intrinsics";
    /// <summary>One marker per struct the helper passes by value: its name is the struct and its parameter the module.</summary>
    public const string FlatStructMarkerType = "TrainerStudio.Runtime.FlatStruct";
    private const string ConstructorName = ".ctor";
    private const int MaximumHandles = 16384, MaximumSequence = 1000000;
    private const BindingFlags Hierarchy = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private readonly Dictionary<string, CatalogPolicy> policies = new Dictionary<string, CatalogPolicy>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Type> namedTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
    private CatalogPolicy policy = CatalogPolicy.Legacy;
    private static readonly Dictionary<string, Type> NamedScalars = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["System.Boolean"] = typeof(bool), ["System.Byte"] = typeof(byte), ["System.SByte"] = typeof(sbyte), ["System.Int16"] = typeof(short),
        ["System.UInt16"] = typeof(ushort), ["System.Int32"] = typeof(int), ["System.UInt32"] = typeof(uint), ["System.Int64"] = typeof(long),
        ["System.UInt64"] = typeof(ulong), ["System.Single"] = typeof(float), ["System.Double"] = typeof(double), ["System.String"] = typeof(string),
        ["System.Char"] = typeof(char), ["System.IntPtr"] = typeof(IntPtr), ["System.UIntPtr"] = typeof(UIntPtr)
    };

    private sealed class CatalogPolicy
    {
        internal static readonly CatalogPolicy Legacy = new CatalogPolicy(false, new HashSet<string>(StringComparer.Ordinal));
        internal readonly bool Extended;
        internal readonly HashSet<string> FlatStructs;
        private CatalogPolicy(bool extended, HashSet<string> flatStructs) { Extended = extended; FlatStructs = flatStructs; }
        internal static CatalogPolicy From(RuntimeBindingCatalog catalog)
        {
            var flat = new HashSet<string>(StringComparer.Ordinal);
            bool extended = false;
            foreach (var member in catalog.Members)
            {
                if (member.Module != IntrinsicModule) continue;
                extended = true;
                if (member.DeclaringType == FlatStructMarkerType && member.ParameterTypes.Count == 1)
                    flat.Add(System.IO.Path.GetFileNameWithoutExtension(member.ParameterTypes[0]) + "|" + member.Name);
            }
            return extended ? new CatalogPolicy(true, flat) : Legacy;
        }
    }

    // The generator and the game must agree on which structs travel by value; an extended catalog lists them.
    private FieldInfo[]? PassedByValue(Type type)
    {
        if (!policy.Extended) return FlatFields(type);
        if (type.IsGenericType || !policy.FlatStructs.Contains(type.Assembly.GetName().Name + "|" + type.FullName)) return null;
        return FlatFields(type) ?? throw new NotSupportedException("The value struct layout changed: " + TypeName(type));
    }

    private static bool SupportedExtendedParameter(Type type)
    {
        if (type.IsPointer) return false;
        if (!type.IsByRef) return true;
        var element = type.GetElementType()!;
        return !element.IsPointer && !element.IsByRef;
    }

    private static string? WideScalarText(object value, Type type) =>
        type == typeof(char) ? ((char)value).ToString() :
        type == typeof(IntPtr) ? ((IntPtr)value).ToInt64().ToString(CultureInfo.InvariantCulture) :
        type == typeof(UIntPtr) ? ((UIntPtr)value).ToUInt64().ToString(CultureInfo.InvariantCulture) : null;

    private static object? WideScalar(string text, Type type)
    {
        if (type == typeof(char)) return text.Length == 1 ? text[0] : throw new ArgumentException("A character argument is exactly one UTF-16 code unit.");
        if (type == typeof(IntPtr)) return new IntPtr(long.Parse(text, CultureInfo.InvariantCulture));
        if (type == typeof(UIntPtr)) return new UIntPtr(ulong.Parse(text, CultureInfo.InvariantCulture));
        return null;
    }

    private object? DecodeParameter(Guid lease, RuntimeValue value, ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        if (!type.IsByRef)
        {
            // An Object parameter also accepts a number, text or enum value, which the game receives boxed.
            if (policy.Extended && type == typeof(object) && value is { IsNull: false, Handle.Length: 0 }) return DecodeDynamic(lease, value);
            return Decode(lease, value, type);
        }
        HelperRuntimeValidation.Validate(value);
        // The method assigns an out value itself; whatever the caller sent is not read.
        if (parameter.IsOut && !parameter.IsIn) return null;
        var element = type.GetElementType()!;
        if (value.TypeName.EndsWith("&", StringComparison.Ordinal))
            value = new RuntimeValue { TypeName = value.TypeName.Substring(0, value.TypeName.Length - 1), Text = value.Text, Handle = value.Handle, IsNull = value.IsNull, Components = value.Components };
        return Decode(lease, value, element);
    }

    // The values of ref and out parameters after the call, in parameter order.
    private void AppendByReferenceResults(Guid lease, RuntimeMemberResult result, ParameterInfo[] parameters, object?[] arguments)
    {
        for (int i = 0; i < parameters.Length; i++)
            if (parameters[i].ParameterType.IsByRef) result.Items.Add(Encode(lease, arguments[i], parameters[i].ParameterType.GetElementType()!));
    }

    private RuntimeMemberResult Construct(Guid lease, RuntimeMemberRequest request, RuntimeMemberDescriptor descriptor, Type type, HelperRuntimeKind runtime, Action check)
    {
        if (!descriptor.IsStatic || descriptor.ValueType != descriptor.DeclaringType) throw new ArgumentException("The constructor binding is invalid.");
        RequireConstructible(type);
        var matches = type.GetConstructors(Hierarchy | BindingFlags.Instance).Where(candidate =>
            candidate.GetParameters().Select(parameter => TypeName(parameter.ParameterType)).SequenceEqual(descriptor.ParameterTypes) &&
            (runtime == HelperRuntimeKind.UnityIl2Cpp || descriptor.MetadataToken == 0 || candidate.MetadataToken == descriptor.MetadataToken)).ToArray();
        if (matches.Length != 1) throw new MissingMethodException("The exact constructor signature is missing or ambiguous: " + descriptor.DeclaringType);
        var parameters = matches[0].GetParameters();
        if (parameters.Any(parameter => !SupportedExtendedParameter(parameter.ParameterType))) throw new NotSupportedException("This constructor uses an unsupported pointer signature.");
        if (request.Arguments.Count != parameters.Length) throw new ArgumentException("Constructor argument count does not match the exact signature.");
        var arguments = parameters.Select((parameter, index) => DecodeParameter(lease, request.Arguments[index], parameter)).ToArray(); check();
        try
        {
            var result = Success("Object constructed.", Encode(lease, matches[0].Invoke(arguments), type));
            AppendByReferenceResults(lease, result, parameters, arguments);
            return result;
        }
        catch (TargetInvocationException error) { throw new InvalidOperationException((error.InnerException ?? error).Message + " The constructor may have partially changed the game; no retry or rollback was made."); }
    }

    private static void RequireConstructible(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || typeof(Delegate).IsAssignableFrom(type))
            throw new NotSupportedException("This type cannot be constructed directly: " + TypeName(type));
        // Unity creates these itself; an instance made by a constructor is not attached to the engine.
        for (Type? current = type; current is not null; current = current.BaseType)
            if (current.FullName is "UnityEngine.Component" or "UnityEngine.ScriptableObject")
                throw new NotSupportedException("Unity creates components and scriptable objects itself. Use AddComponent or ScriptableObject.CreateInstance instead of a constructor.");
    }

    private RuntimeMemberResult BrowseSequence(Guid lease, object target, RuntimeMemberRequest request, Action check)
    {
        if (target is string || !(target is IEnumerable sequence)) throw new NotSupportedException("This object is not a collection that can be listed.");
        Type element = SequenceElement(target.GetType());
        var result = Success("Collection page read."); int total = 0;
        foreach (object? item in sequence)
        {
            if ((total & 255) == 0) check();
            if (total >= request.Offset && result.Items.Count < request.Count) result.Items.Add(Encode(lease, item, element));
            if (++total > MaximumSequence) throw new InvalidOperationException("The collection has more than 1,000,000 elements.");
        }
        result.Total = total; result.HasMore = request.Offset + result.Items.Count < total;
        return result;
    }

    private RuntimeMemberResult WriteSequenceItem(Guid lease, object target, RuntimeMemberRequest request, Action check)
    {
        if (!(target is IList list)) throw new NotSupportedException("Only arrays, List<T> and other indexed lists can be written by position.");
        if (request.Arguments.Count != 1) throw new ArgumentException("Writing a collection item requires exactly one value.");
        if (list.IsReadOnly) throw new InvalidOperationException("This collection is readonly.");
        if (request.Offset >= list.Count) throw new IndexOutOfRangeException("The collection slot is unavailable.");
        Type element = SequenceElement(target.GetType()); object? value = Decode(lease, request.Arguments[0], element);
        check(); list[request.Offset] = value;
        return Success("Collection item written and read back.", Encode(lease, list[request.Offset], element));
    }

    private static Type SequenceElement(Type type)
    {
        if (type.IsArray) return type.GetElementType()!;
        var typed = type.GetInterfaces().Where(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>)).ToArray();
        return typed.Length == 1 ? typed[0].GetGenericArguments()[0] : typeof(object);
    }

    // ---------- Access by name ----------
    // Reaches what a typed catalog cannot describe: members of generic and framework types, properties,
    // and types outside the catalogued assemblies. The script names the member and the game resolves it.
    private RuntimeMemberResult ExecuteIntrinsic(Guid lease, RuntimeMemberRequest request, RuntimeMemberDescriptor descriptor, object? target, Action check)
    {
        if (request.Operation != RuntimeMemberOperation.InvokeMethod || descriptor.DeclaringType != IntrinsicType)
            throw new ArgumentException("This catalog entry is not a runtime operation.");
        var values = request.Arguments;
        check();
        try
        {
            switch (descriptor.Name)
            {
                case "TypeOf":
                    if (target is not null || values.Count != 2) throw new ArgumentException("TypeOf takes an assembly name and a type name.");
                    return Success("Type resolved.", Encode(lease, NamedType(Text(values[0]), Text(values[1])), typeof(object)));
                case "New":
                {
                    var type = RequireType(target);
                    var arguments = values.Select(value => DecodeDynamic(lease, value)).ToArray(); check();
                    return Success("Object constructed.", EncodeDynamic(lease, CreateDynamic(type, arguments), type));
                }
                case "Get": case "GetStatic":
                {
                    bool shared = descriptor.Name == "GetStatic";
                    if (values.Count != 1) throw new ArgumentException("Reading a member by name takes its name.");
                    object? value = GetDynamic(MemberOwner(target, shared), shared ? null : target, Text(values[0]), shared, out var declared);
                    return Success("Member read.", EncodeDynamic(lease, value, declared));
                }
                case "Set": case "SetStatic":
                {
                    bool shared = descriptor.Name == "SetStatic";
                    if (values.Count != 2) throw new ArgumentException("Writing a member by name takes its name and one value.");
                    object? value = DecodeDynamic(lease, values[1]); check();
                    SetDynamic(MemberOwner(target, shared), shared ? null : target, Text(values[0]), shared, value);
                    return Success("Member written.");
                }
                case "Call": case "CallStatic":
                {
                    bool shared = descriptor.Name == "CallStatic";
                    if (values.Count < 1) throw new ArgumentException("Calling a member by name takes its name.");
                    var owner = MemberOwner(target, shared); string name = Text(values[0]);
                    var arguments = values.Skip(1).Select(value => DecodeDynamic(lease, value)).ToArray();
                    var method = (MethodInfo)Bind(Methods(owner, name, shared), arguments, out var bound, TypeName(owner) + "." + name); check();
                    object? returned = method.Invoke(shared ? null : target, bound);
                    var result = Success("Method completed.", EncodeDynamic(lease, returned, method.ReturnType));
                    AppendByReferenceResults(lease, result, method.GetParameters(), bound);
                    return result;
                }
            }
        }
        catch (TargetInvocationException error) { throw new InvalidOperationException((error.InnerException ?? error).Message + " The call may have partially changed the game; no retry or rollback was made."); }
        throw new NotSupportedException("This runtime does not provide '" + descriptor.Name + "'. Restart the game to load the current Trainer Studio runtime.");
    }

    private static string Text(RuntimeValue value)
    {
        HelperRuntimeValidation.Validate(value);
        if (value.IsNull || value.Handle.Length != 0 || value.Components.Count != 0 || value.TypeName.Length != 0 && value.TypeName != "System.String")
            throw new ArgumentException("A name argument must be text.");
        return value.Text;
    }

    private static Type RequireType(object? target) => target as Type ?? throw new ArgumentException("This operation needs a type obtained from TypeOf.");
    private static Type MemberOwner(object? target, bool shared) => shared ? RequireType(target) :
        (target ?? throw new InvalidOperationException("The target object is null or unavailable.")).GetType();

    private Type NamedType(string assembly, string name)
    {
        if (name.Length == 0) throw new ArgumentException("Name the type to resolve.");
        string stem = assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || assembly.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? assembly.Substring(0, assembly.Length - 4) : assembly;
        string key = stem + "|" + name;
        if (namedTypes.TryGetValue(key, out var known)) return known;
        var matches = new List<Type>();
        foreach (var candidate in assemblies())
        {
            if (stem.Length != 0 && candidate.GetName().Name != stem) continue;
            Type? found;
            try { found = candidate.GetType(name, false); }
            catch (Exception error) when (error is ArgumentException || error is System.IO.IOException || error is BadImageFormatException || error is TypeLoadException) { found = null; }
            if (found is not null && !matches.Contains(found)) matches.Add(found);
        }
        if (matches.Count == 0) throw new TypeLoadException("The game has not loaded a type named " + name + (stem.Length == 0 ? "." : " in " + stem + "."));
        if (matches.Count > 1) throw new AmbiguousMatchException("Several loaded assemblies define " + name + ". Name its assembly: " +
            string.Join(", ", matches.Select(match => match.Assembly.GetName().Name).ToArray()) + ".");
        namedTypes[key] = matches[0];
        return matches[0];
    }

    private object? DecodeDynamic(Guid lease, RuntimeValue value)
    {
        HelperRuntimeValidation.Validate(value);
        if (value.IsNull) return null;
        if (value.Handle.Length != 0) return GetHandle(lease, value.Handle);
        if (value.Components.Count != 0) return Decode(lease, value, NamedType("", value.TypeName));
        if (value.TypeName.Length == 0) return value.Text;
        if (NamedScalars.TryGetValue(value.TypeName, out var scalar)) return Decode(lease, value, scalar);
        var named = NamedType("", value.TypeName);
        if (!named.IsEnum) throw new ArgumentException("A value passed by name must be a number, text, enum, by-value struct or object reference.");
        return Decode(lease, value, named);
    }

    private RuntimeValue EncodeDynamic(Guid lease, object? value, Type declared)
    {
        if (declared == typeof(void)) return new RuntimeValue { TypeName = "System.Void", IsNull = true };
        return value is null ? new RuntimeValue { TypeName = TypeName(Nullable.GetUnderlyingType(declared) ?? declared), IsNull = true } : Encode(lease, value, value.GetType());
    }

    private static object CreateDynamic(Type type, object?[] arguments)
    {
        RequireConstructible(type);
        if (type.IsValueType && arguments.Length == 0) return Activator.CreateInstance(type)!;
        var constructor = (ConstructorInfo)Bind(type.GetConstructors(Hierarchy | BindingFlags.Instance), arguments, out var bound, TypeName(type) + " constructor");
        return constructor.Invoke(bound);
    }

    private static object? GetDynamic(Type type, object? target, string name, bool shared, out Type declared)
    {
        var flags = Hierarchy | (shared ? BindingFlags.Static : BindingFlags.Instance);
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            var field = current.GetField(name, flags);
            if (field is not null)
            {
                if (field.FieldType.IsPointer || field.FieldType.IsByRef) throw new NotSupportedException("Pointer and by-reference members cannot be read.");
                declared = field.FieldType; return field.GetValue(target);
            }
            var property = current.GetProperties(flags).FirstOrDefault(candidate => candidate.Name == name && candidate.GetIndexParameters().Length == 0 && candidate.GetGetMethod(true) is not null);
            if (property is not null)
            {
                if (property.PropertyType.IsPointer || property.PropertyType.IsByRef) throw new NotSupportedException("Pointer and by-reference members cannot be read.");
                declared = property.PropertyType; return property.GetValue(target, null);
            }
        }
        throw new MissingMemberException("No " + (shared ? "static" : "instance") + " field or property named " + name + " exists on " + TypeName(type) + ".");
    }

    private static void SetDynamic(Type type, object? target, string name, bool shared, object? value)
    {
        var flags = Hierarchy | (shared ? BindingFlags.Static : BindingFlags.Instance);
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            var field = current.GetField(name, flags);
            if (field is not null)
            {
                if (field.IsLiteral) throw new InvalidOperationException("A constant cannot be written.");
                if (!Coerce(value, field.FieldType, out var converted, out _)) throw new ArgumentException("The value does not fit " + TypeName(field.FieldType) + " " + name + ".");
                field.SetValue(target, converted); return;
            }
            var property = current.GetProperties(flags).FirstOrDefault(candidate => candidate.Name == name && candidate.GetIndexParameters().Length == 0 && candidate.GetSetMethod(true) is not null);
            if (property is not null)
            {
                if (!Coerce(value, property.PropertyType, out var converted, out _)) throw new ArgumentException("The value does not fit " + TypeName(property.PropertyType) + " " + name + ".");
                property.SetValue(target, converted, null); return;
            }
        }
        throw new MissingMemberException("No writable " + (shared ? "static" : "instance") + " field or property named " + name + " exists on " + TypeName(type) + ".");
    }

    // The most derived declaration of each signature; open generic methods have no types to bind.
    private static List<MethodBase> Methods(Type type, string name, bool shared)
    {
        var flags = Hierarchy | (shared ? BindingFlags.Static : BindingFlags.Instance);
        var found = new List<MethodBase>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        for (Type? current = type; current is not null; current = current.BaseType)
            foreach (var method in current.GetMethods(flags))
                if (method.Name == name && !method.IsGenericMethodDefinition && !method.ContainsGenericParameters &&
                    seen.Add(string.Join(",", method.GetParameters().Select(parameter => TypeName(parameter.ParameterType)).ToArray())))
                    found.Add(method);
        if (found.Count == 0) throw new MissingMethodException("No " + (shared ? "static" : "instance") + " method named " + name + " exists on " + TypeName(type) + ".");
        return found;
    }

    private static MethodBase Bind(IEnumerable<MethodBase> candidates, object?[] arguments, out object?[] bound, string description)
    {
        MethodBase? best = null; object?[]? bestArguments = null; int bestScore = int.MinValue; bool tied = false;
        foreach (var candidate in candidates)
        {
            var parameters = candidate.GetParameters();
            if (arguments.Length > parameters.Length || parameters.Any(parameter => !SupportedExtendedParameter(parameter.ParameterType))) continue;
            if (candidate is MethodInfo { ReturnType: { } returned } && (returned.IsPointer || returned.IsByRef)) continue;
            var converted = new object?[parameters.Length]; int score = 0; bool usable = true;
            for (int i = 0; i < parameters.Length && usable; i++)
            {
                var parameter = parameters[i]; var wanted = parameter.ParameterType;
                if (i >= arguments.Length)
                {
                    // An omitted trailing argument takes the declared default.
                    if (!parameter.IsOptional) { usable = false; break; }
                    object? fallback = parameter.DefaultValue;
                    converted[i] = fallback is null || fallback == DBNull.Value || fallback == Type.Missing ? (wanted.IsValueType && Nullable.GetUnderlyingType(wanted) is null ? Activator.CreateInstance(wanted) : null) : fallback;
                    score--; continue;
                }
                if (wanted.IsByRef)
                {
                    wanted = wanted.GetElementType()!;
                    if (parameter.IsOut && !parameter.IsIn) { converted[i] = null; continue; }
                }
                usable = Coerce(arguments[i], wanted, out converted[i], out int gained);
                score += gained;
            }
            if (!usable) continue;
            if (score > bestScore) { best = candidate; bestArguments = converted; bestScore = score; tied = false; }
            else if (score == bestScore) tied = true;
        }
        if (best is null) throw new MissingMethodException("No overload of " + description + " accepts these " + arguments.Length.ToString(CultureInfo.InvariantCulture) + " argument(s).");
        if (tied) throw new AmbiguousMatchException("Several overloads of " + description + " accept these arguments. Pass values of the exact parameter types.");
        bound = bestArguments!;
        return best;
    }

    // Exact types rank above compatible references, which rank above the numeric conversions C# applies to literals.
    private static bool Coerce(object? value, Type wanted, out object? converted, out int score)
    {
        converted = value; score = 0;
        var underlying = Nullable.GetUnderlyingType(wanted);
        if (value is null) return !wanted.IsValueType || underlying is not null;
        wanted = underlying ?? wanted;
        var actual = value.GetType();
        if (wanted == actual) { score = 4; return true; }
        if (wanted.IsInstanceOfType(value)) { score = 3; return true; }
        if (wanted.IsEnum && Integral(actual) && actual != typeof(char)) { converted = Enum.ToObject(wanted, value); score = 1; return true; }
        if (!Numeric(wanted) || !Numeric(actual)) return false;
        try { converted = Convert.ChangeType(value, wanted, CultureInfo.InvariantCulture); }
        catch (Exception error) when (error is OverflowException || error is InvalidCastException || error is FormatException) { return false; }
        // A fraction is never silently dropped to fit an integer parameter.
        if (Integral(wanted) && !Integral(actual) && Convert.ToDouble(value, CultureInfo.InvariantCulture) != Convert.ToDouble(converted, CultureInfo.InvariantCulture)) return false;
        score = Integral(actual) || !Integral(wanted) ? 2 : 1;
        return true;
    }
    private static bool Integral(Type type) => type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) || type == typeof(char);
    private static bool Numeric(Type type) => Integral(type) || type == typeof(float) || type == typeof(double);
}
