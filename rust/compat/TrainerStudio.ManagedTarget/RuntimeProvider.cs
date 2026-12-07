using System.Collections.Generic;
using System;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using TrainerStudio.Core;
namespace TrainerStudio.HelperRuntime;
/// <summary>Typed marshalling for native provider qualification and configuration.</summary>
public static class RuntimeProvider
{
    public static Dictionary<string, string> MonoConfiguration(string path) => NativeTarget.Call(new JObject { ["op"] = "provider.monoConfig", ["path"] = path }).ToObject<Dictionary<string, string>>(NativeTarget.Serializer)!;
    public static bool BootstrapLocation(string executable, string configured, string bootstrapDirectory) => (bool)NativeTarget.Call(new JObject { ["op"] = "provider.bootstrap", ["executable"] = executable, ["configured"] = configured, ["bootstrapDirectory"] = bootstrapDirectory });
    public static string Verify(HelperRuntimeKind runtime, string executable) => NativeTarget.Call(new JObject { ["op"] = "provider.verify", ["runtime"] = runtime.ToString(), ["executable"] = executable }).ToString(Newtonsoft.Json.Formatting.None);
    public static void WaitUntilReady(Func<bool> probe) => NativeTarget.Call(new JObject { ["op"] = "provider.wait" }, _ => new JValue(probe()));
    private static JObject AssemblyInfo(Assembly assembly)
    { string location; try { location = assembly.IsDynamic ? "" : assembly.Location; } catch (Exception) { location = ""; } return new JObject { ["name"] = assembly.GetName().Name, ["path"] = location, ["isDynamic"] = assembly.IsDynamic }; }
    public static Assembly? SelectGameAssembly(string module, string path)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies(); var selected = NativeTarget.Call(new JObject { ["op"] = "provider.assembly", ["module"] = module, ["path"] = path, ["assemblies"] = new JArray(assemblies.Select(AssemblyInfo)) }); return selected.Type == JTokenType.Null ? null : assemblies[(int)selected];
    }
    public static IEnumerable<Assembly> SelectGameAssemblies(string interop, string game, IEnumerable<RuntimeModuleIdentity> modules)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies(); var selected = NativeTarget.Call(new JObject { ["op"] = "provider.assemblyFilter", ["interop"] = interop, ["game"] = game, ["modules"] = NativeTarget.Token(modules), ["assemblies"] = new JArray(assemblies.Select(AssemblyInfo)) }); return selected.Values<int>().Select(index => assemblies[index]).ToArray();
    }
    private static JObject MethodInfo(MethodInfo method) => new JObject { ["name"] = method.Name, ["isStatic"] = method.IsStatic, ["returnType"] = RuntimeReflectionEngine.TypeName(method.ReturnType), ["token"] = method.MetadataToken, ["parameters"] = new JArray(method.GetParameters().Select(p => RuntimeReflectionEngine.TypeName(p.ParameterType))) };
    public static void ValidateDispatcher(HelperRuntimeKind runtime, MethodInfo method, MethodInfo? callback = null) => NativeTarget.Call(new JObject { ["op"] = "provider.dispatcher", ["runtime"] = runtime.ToString(), ["method"] = MethodInfo(method), ["callback"] = callback is null ? JValue.CreateNull() : MethodInfo(callback) });
}
