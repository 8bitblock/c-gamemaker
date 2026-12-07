using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Unity.IL2CPP;

namespace BloonsTD6.Workshop;

[BepInPlugin("trainerstudio.bloons.workshop", "Bloons TD6 Tower Workshop", "1.0.0")]
public sealed class WorkshopPlugin : BasePlugin
{
    private static BridgeServer? server;
    private static GameActions? actions;

    public override void Load()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new NotSupportedException("This workshop requires Windows x64.");
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), "BloonsTD6.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This plugin is for BloonsTD6.exe only.");
        VerifyGameBuild(Paths.GameRootPath);
        try
        {
            server = new BridgeServer(request => (actions ??= new GameActions()).Execute(request),
                () => (actions ??= new GameActions()).Tick(), error => Log.LogError(error));
            AddPump();
            _ = server.StartAsync().ContinueWith(task => Log.LogError("Workshop transport stopped: " + task.Exception),
                TaskContinuationOptions.OnlyOnFaulted);
            Log.LogInfo("Tower Workshop ready. Requests are dispatched on the Unity update thread.");
        }
        catch { server?.Dispose(); server = null; throw; }
    }

    public static void Pump() => server?.Pump();

    public override bool Unload()
    {
        server?.Dispose(); server = null;
        if ((object?)actions is IDisposable disposable) disposable.Dispose();
        actions = null;
        return true;
    }

    internal static void VerifyGameBuild(string directory)
    {
        var expected = new Dictionary<string, string>
        {
            ["BloonsTD6.exe"] = "87A2FBB4FA82A67BAE78CAB377BB9F50EACC2865A05AA63DAFF64CE1A2927CAF",
            ["GameAssembly.dll"] = "CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C",
            ["UnityPlayer.dll"] = "EEA205BECA44A252E1751E57EC5A1F866EEE2A9B4066263E5089BDE7D70C7350",
            ["BloonsTD6_Data/il2cpp_data/Metadata/global-metadata.dat"] = "FE394723C3FAC17693C519526ECA172B7A8BA400CE05D6CD9600670D97A8F3F9"
        };
        foreach (var file in expected)
        {
            using var stream = File.OpenRead(Path.Combine(directory, file.Key.Replace('/', Path.DirectorySeparatorChar)));
            using var hash = SHA256.Create();
            if (!Convert.ToHexString(hash.ComputeHash(stream)).Equals(file.Value, StringComparison.Ordinal))
                throw new InvalidOperationException("Unsupported BTD6 build: " + file.Key + ". Revalidate this plugin before using another game version.");
        }
    }

    private static void AddPump()
    {
        // This registration pattern is qualified against the pinned BepInEx791
        // stack and this game's Unity6000.3.23f1 interop assemblies.
        var mono = Type.GetType("UnityEngine.MonoBehaviour, UnityEngine.CoreModule", true)!;
        var parent = mono.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, new[] { typeof(IntPtr) }, null) ?? throw new MissingMethodException("Unity's interop MonoBehaviour constructor is unavailable.");
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("BloonsTD6.Workshop.UnityPump"), AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule("Pump").DefineType("BloonsTD6WorkshopPump", TypeAttributes.Public | TypeAttributes.Sealed, mono);
        var constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(IntPtr) });
        var il = constructor.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, parent); il.Emit(OpCodes.Ret);
        var update = type.DefineMethod("Update", MethodAttributes.Public, typeof(void), Type.EmptyTypes);
        il = update.GetILGenerator(); il.Emit(OpCodes.Call, typeof(WorkshopPlugin).GetMethod(nameof(Pump))!); il.Emit(OpCodes.Ret);
        var component = type.CreateType()!;
        var add = typeof(IL2CPPChainloader).GetMethod("AddUnityComponent", BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(Type) }, null) ?? throw new MissingMethodException("BepInEx cannot register the workshop update component.");
        add.Invoke(null, new object[] { component });
    }
}
