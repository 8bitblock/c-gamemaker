using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

// Direct CLR engine interop: metadata inventory, exact member invocation and GC
// roots. The native caller supplies every selected type/member and boxed value.
internal sealed class ClrPrimitives
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private readonly Func<IEnumerable<Assembly>> assemblies;
    private readonly Action<RuntimeMemberRequest>? context;
    private readonly IRuntimeMethodHooks? hooks;
    private readonly Action<string, object?> fired;
    private readonly Dictionary<long, object> objects = new Dictionary<long, object>();
    private readonly Dictionary<long, MemberInfo> metadata = new Dictionary<long, MemberInfo>();
    private readonly Dictionary<MemberInfo, long> metadataIds = new Dictionary<MemberInfo, long>();
    private readonly object gate = new object();
    private long next;
    internal Action Check = () => { };
    internal ClrPrimitives(Func<IEnumerable<Assembly>> assemblies, Action<RuntimeMemberRequest>? context, IRuntimeMethodHooks? hooks, Action<string, object?> fired)
    { this.assemblies = assemblies; this.context = context; this.hooks = hooks; this.fired = fired; }
    private long Meta(MemberInfo member) { if (metadataIds.TryGetValue(member, out long id)) return id; id = ++next; metadataIds[member] = id; metadata[id] = member; return id; }
    private T Meta<T>(JToken? id) where T : MemberInfo => (T)metadata[(long)id!];
    private object? Object(JToken? id) => id is null || id.Type == JTokenType.Null ? null : objects[(long)id];
    internal JToken ObjectToken(object? value)
    {
        lock (gate)
        {
            if (value is null) return JValue.CreateNull();
            foreach (var pair in objects) if (ReferenceEquals(pair.Value, value)) return new JObject { ["id"] = pair.Key, ["typeId"] = Meta(value.GetType()) };
            long id = ++next; objects[id] = value; return new JObject { ["id"] = id, ["typeId"] = Meta(value.GetType()) };
        }
    }
    private JObject TypeSummary(Type type) => new JObject
    {
        ["id"] = Meta(type), ["name"] = RuntimeReflectionEngine.TypeName(type), ["isByRef"] = type.IsByRef, ["isPointer"] = type.IsPointer,
        ["isTask"] = typeof(Task).IsAssignableFrom(type), ["isEnumerator"] = typeof(IEnumerator).IsAssignableFrom(type), ["isDelegate"] = typeof(Delegate).IsAssignableFrom(type)
    };
    private JObject Field(FieldInfo field) => new JObject
    {
        ["kind"] = "field", ["id"] = Meta(field), ["name"] = field.Name, ["type"] = TypeSummary(field.FieldType), ["declaringType"] = Meta(field.DeclaringType!),
        ["isStatic"] = field.IsStatic, ["isReadOnly"] = field.IsInitOnly, ["isLiteral"] = field.IsLiteral, ["isThreadStatic"] = field.IsDefined(typeof(ThreadStaticAttribute), false),
        ["isPublic"] = field.IsPublic, ["token"] = field.MetadataToken
    };
    private JObject Property(PropertyInfo property) => new JObject
    {
        ["kind"] = "property", ["id"] = Meta(property), ["name"] = property.Name, ["type"] = TypeSummary(property.PropertyType),
        ["isStatic"] = (property.GetGetMethod(true) ?? property.GetSetMethod(true))?.IsStatic ?? false,
        ["isReadOnly"] = property.GetSetMethod(true) is null, ["indexCount"] = property.GetIndexParameters().Length,
        ["canRead"] = property.GetGetMethod(true) is not null, ["canWrite"] = property.GetSetMethod(true) is not null
    };
    private JObject Method(MethodInfo method)
    {
        bool hasBody; try { hasBody = method.GetMethodBody() is not null; } catch (Exception) { hasBody = false; }
        return new JObject
        {
            ["id"] = Meta(method), ["name"] = method.Name, ["declaringType"] = Meta(method.DeclaringType!), ["isStatic"] = method.IsStatic,
            ["isGeneric"] = method.IsGenericMethod || method.ContainsGenericParameters, ["isAbstract"] = method.IsAbstract, ["hasBody"] = hasBody,
            ["async"] = method.GetCustomAttributesData().Any(a => a.AttributeType.FullName is "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute"),
            ["token"] = method.MetadataToken, ["returnType"] = TypeSummary(method.ReturnType),
            ["parameters"] = new JArray(method.GetParameters().Select(p => new JObject { ["type"] = TypeSummary(p.ParameterType), ["isOut"] = p.IsOut }))
        };
    }
    private JObject TypeInfo(Type type)
    {
        var result = TypeSummary(type); var bases = new JArray(); for (Type? parent = type; parent is not null; parent = parent.BaseType) bases.Add(RuntimeReflectionEngine.TypeName(parent));
        result["isValueType"] = type.IsValueType; result["isEnum"] = type.IsEnum; result["enumType"] = type.IsEnum ? TypeSummary(Enum.GetUnderlyingType(type)) : JValue.CreateNull();
        result["isPrimitive"] = type.IsPrimitive; result["isArray"] = type.IsArray; result["rank"] = type.IsArray ? type.GetArrayRank() : 0;
        result["elementType"] = type.HasElementType ? Meta(type.GetElementType()!) : 0; result["genericDefinition"] = type.IsGenericType ? type.GetGenericTypeDefinition().FullName : "";
        result["genericArguments"] = new JArray(type.IsGenericType ? type.GetGenericArguments().Select(t => Meta(t)) : Enumerable.Empty<long>()); result["baseNames"] = bases;
        result["fields"] = new JArray(type.GetFields(Declared).Select(Field)); result["methods"] = new JArray(type.GetMethods(Declared).Select(Method)); result["properties"] = new JArray(type.GetProperties(Any).Select(Property)); return result;
    }
    internal JToken Invoke(JObject request)
    {
        lock (gate)
        {
            switch ((string?)request["op"])
            {
                case "scope.begin": return JValue.CreateNull();
                case "scope.end":
                    var keep = new HashSet<long>(request["keep"]!.Values<long>()); foreach (long id in objects.Keys.Where(id => !keep.Contains(id)).ToArray()) objects.Remove(id); return JValue.CreateNull();
                case "check": Check(); return JValue.CreateNull();
                case "context": context?.Invoke(request["request"]!.ToObject<RuntimeMemberRequest>(NativeTarget.Serializer)!); return JValue.CreateNull();
                case "type.find":
                    string module = System.IO.Path.GetFileNameWithoutExtension((string)request["module"]!), name = (string)request["name"]!;
                    return new JArray(assemblies().Where(a => string.Equals(a.GetName().Name, module, StringComparison.Ordinal)).Select(a => a.GetType(name, false, false)).Where(t => t is not null).Select(t => TypeSummary(t!)));
                case "type.info": return TypeInfo(Meta<Type>(request["type"]));
                case "thread.current": return ObjectToken(System.Threading.Thread.CurrentThread);
                case "type.isInstance": return new JValue(Meta<Type>(request["type"]).IsInstanceOfType(Object(request["object"])));
                case "field.get": return ObjectToken(Meta<FieldInfo>(request["field"]).GetValue(Object(request["target"])));
                case "field.set": Meta<FieldInfo>(request["field"]).SetValue(Object(request["target"]), Object(request["value"])); return JValue.CreateNull();
                case "property.get": return ObjectToken(Meta<PropertyInfo>(request["field"]).GetValue(Object(request["target"]), null));
                case "property.set": Meta<PropertyInfo>(request["field"]).SetValue(Object(request["target"]), Object(request["value"]), null); return JValue.CreateNull();
                case "method.invoke": return ObjectToken(Meta<MethodInfo>(request["method"]).Invoke(Object(request["target"]), request["arguments"]!.Select(Object).ToArray()));
                case "object.scalar":
                    object value = Object(request["object"])!; if (value.GetType().IsEnum) value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture);
                    return new JValue(value is float single ? single.ToString("R", CultureInfo.InvariantCulture) : value is double number ? number.ToString("R", CultureInfo.InvariantCulture) : value is bool flag ? flag ? "true" : "false" : Convert.ToString(value, CultureInfo.InvariantCulture));
                case "object.createScalar":
                    Type type = Meta<Type>(request["type"]); object? scalar = Convert.ChangeType((string)request["text"]!, type.IsEnum ? Enum.GetUnderlyingType(type) : type, CultureInfo.InvariantCulture);
                    return ObjectToken(type.IsEnum ? Enum.ToObject(type, scalar!) : scalar);
                case "object.createStruct":
                    object boxed = Activator.CreateInstance(Meta<Type>(request["type"]))!; foreach (var field in request["fields"]!) Meta<FieldInfo>(field["field"]).SetValue(boxed, Object(field["value"])); return ObjectToken(boxed);
                case "object.equals": return new JValue(Equals(Object(request["left"]), Object(request["right"])));
                case "object.referenceEquals": return new JValue(ReferenceEquals(Object(request["left"]), Object(request["right"])));
                case "collection.count":
                    object collection = Object(request["target"])!; return new JValue((string?)request["mode"] == "array" ? ((Array)collection).Length : (string?)request["mode"] == "list" ? ((IList)collection).Count : Convert.ToInt32(Meta<PropertyInfo>(request["property"]).GetValue(collection, null), CultureInfo.InvariantCulture));
                case "collection.get":
                    object items = Object(request["target"])!; int index = (int)request["index"]!; return ObjectToken((string?)request["mode"] == "array" ? ((Array)items).GetValue(index) : (string?)request["mode"] == "list" ? ((IList)items)[index] : Meta<PropertyInfo>(request["property"]).GetValue(items, new object[] { index }));
                case "collection.set":
                    object target = Object(request["target"])!; int at = (int)request["index"]!; object? item = Object(request["value"]);
                    if ((string?)request["mode"] == "array") ((Array)target).SetValue(item, at); else if ((string?)request["mode"] == "list") ((IList)target)[at] = item; else Meta<PropertyInfo>(request["property"]).SetValue(target, item, new object[] { at }); return JValue.CreateNull();
                case "hook.register":
                    string key = (string)request["key"]!; (hooks ?? throw new NotSupportedException("This provider has no CLR hook engine.")).Register(key, Meta<MethodInfo>(request["method"]), instance => fired(key, instance)); return JValue.CreateNull();
                case "hook.remove": hooks?.Remove((string)request["key"]!); return JValue.CreateNull();
                default: throw new NotSupportedException("Unknown direct CLR primitive: " + request["op"]);
            }
        }
    }
}
