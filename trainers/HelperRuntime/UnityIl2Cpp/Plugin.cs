using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;

[BepInPlugin("trainerstudio.helper.runtime", "Trainer Studio Helper Runtime", "1.0.0")]
public sealed class TrainerStudioHelperPlugin : BasePlugin
{
    private static HelperRuntimeServer? server;
    public override void Load()
    {
        if (!Environment.Is64BitProcess) throw new NotSupportedException("Trainer Studio's Unity runtime requires x64.");
        string folder = Path.GetDirectoryName(typeof(TrainerStudioHelperPlugin).Assembly.Location)!;
        try
        {
            // Let BepInEx's installed interop resolver load the matching proxies.
            // The original native game assemblies are never Assembly.Load targets.
            string interop = Path.GetFullPath(Path.Combine(Paths.BepInExRootPath, "interop")) + Path.DirectorySeparatorChar;
            var loadedNames = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(interop, "*.dll"))
            {
                string? name = AssemblyName.GetAssemblyName(file).Name;
                if (name is not null && loadedNames.Add(name)) Assembly.LoadFrom(file);
            }
            IEnumerable<Assembly> GameAssemblies() => AppDomain.CurrentDomain.GetAssemblies().Where(assembly =>
            {
                if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) return false;
                string location = Path.GetFullPath(assembly.Location);
                // Framework/serializer assemblies already loaded in CoreCLR may
                // share native game library names. Never resolve those as game
                // bindings. Managed plugin fixtures must be explicitly hashed
                // in the installed binding, just like every other input.
                return location.StartsWith(interop, StringComparison.OrdinalIgnoreCase) || server is not null && server.Modules.Any(module =>
                    Path.GetFullPath(Path.Combine(Paths.GameRootPath, module.RelativePath.Replace('/', Path.DirectorySeparatorChar))).Equals(location, StringComparison.OrdinalIgnoreCase));
            });
            server = HelperRuntimeServer.FromDirectory(Path.Combine(folder, "bindings"), Paths.GameRootPath, HelperRuntimeKind.UnityIl2Cpp, assemblies: GameAssemblies);
            _ = server.Completion.ContinueWith(task => Log.LogError("Helper runtime transport stopped: " + task.Exception), TaskContinuationOptions.OnlyOnFaulted);
            AddPump();
        }
        catch (Exception error) { server?.Dispose(); server = null; Log.LogError("Helper runtime unavailable: " + error.GetBaseException().Message); }
    }

    public static void Pump() => server?.Pump();
    public override bool Unload() { server?.Dispose(); server = null; return true; }

    private static void AddPump()
    {
        // Generate the tiny component against the installed Unity interop types.
        // This avoids compiling a plugin against one game's stripped Unity API.
        var mono = Type.GetType("UnityEngine.MonoBehaviour, UnityEngine.CoreModule", true)!;
        var parent = mono.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(IntPtr) }, null)
            ?? throw new MissingMethodException("The Unity interop MonoBehaviour constructor is unavailable.");
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("TrainerStudio.HelperRuntime.UnityPump"), AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule("Pump").DefineType("TrainerStudioRuntimePump", TypeAttributes.Public | TypeAttributes.Sealed, mono);
        var constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(IntPtr) });
        var il = constructor.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, parent); il.Emit(OpCodes.Ret);
        var update = type.DefineMethod("Update", MethodAttributes.Public, typeof(void), Type.EmptyTypes);
        il = update.GetILGenerator(); il.Emit(OpCodes.Call, typeof(TrainerStudioHelperPlugin).GetMethod(nameof(Pump))!); il.Emit(OpCodes.Ret);
        var component = type.CreateType()!;
        var add = typeof(IL2CPPChainloader).GetMethod("AddUnityComponent", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null)
            ?? throw new MissingMethodException("The installed BepInEx cannot add a Unity runtime component.");
        add.Invoke(null, new object[] { component });
    }
}
