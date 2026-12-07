using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

/// <summary>Runs the emitted hook CIL against owned stand-ins; never loads or starts Terraria.</summary>
internal static class HookBehaviorChecks
{
    internal static void Run(MethodDefinition original)
    {
        using var fixture = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("TerrariaRangeHookFixture", new Version(1, 0)),
            "TerrariaRangeHookFixture", ModuleKind.Dll);
        var module = fixture.MainModule;
        var type = new TypeDefinition("Fixture", "RangeHook", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract |
            Mono.Cecil.TypeAttributes.Sealed | Mono.Cecil.TypeAttributes.BeforeFieldInit, module.ImportReference(typeof(object)));
        module.Types.Add(type);
        var extra = new FieldDefinition("ExtraTiles", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, module.TypeSystem.Int32);
        type.Fields.Add(extra);
        var method = new MethodDefinition("GetExtraTiles", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
            module.TypeSystem.Int32);
        method.Parameters.Add(new("player", Mono.Cecil.ParameterAttributes.None, module.ImportReference(typeof(CheckRuntimePlayer))));
        method.Parameters.Add(new("settings", Mono.Cecil.ParameterAttributes.None, new ByReferenceType(module.ImportReference(typeof(CheckRuntimeSettings)))));
        type.Methods.Add(method);
        method.Body.InitLocals = original.Body.InitLocals;
        method.Body.MaxStackSize = original.Body.MaxStackSize;
        foreach (var variable in original.Body.Variables)
        {
            if (variable.VariableType.FullName != "System.Int32") throw new InvalidOperationException("Unexpected hook local type.");
            method.Body.Variables.Add(new(module.TypeSystem.Int32));
        }
        var map = original.Body.Instructions.ToDictionary(item => item, item => Instruction.Create(OpCodes.Nop));
        foreach (var instruction in original.Body.Instructions)
        {
            var copy = map[instruction]; copy.OpCode = instruction.OpCode;
            copy.Operand = instruction.Operand switch
            {
                Instruction target => map[target],
                VariableDefinition variable => method.Body.Variables[variable.Index],
                ParameterDefinition parameter => method.Parameters[parameter.Index],
                FieldReference field => Field(field),
                MethodReference member when member.Name == "get_HasValue" && member.DeclaringType.FullName == "System.Nullable`1<System.Int32>" =>
                    module.ImportReference(typeof(int?).GetProperty(nameof(Nullable<int>.HasValue))!.GetMethod!),
                MethodReference member => throw new InvalidOperationException("Unexpected hook method dependency: " + member.FullName),
                _ => instruction.Operand
            };
            method.Body.Instructions.Add(copy);
        }
        using var bytes = new MemoryStream(); fixture.Write(bytes);
        var loaded = Assembly.Load(bytes.ToArray());
        var fixtureType = loaded.GetType("Fixture.RangeHook", throwOnError: true)!;
        var setting = fixtureType.GetField("ExtraTiles")!;
        var call = fixtureType.GetMethod("GetExtraTiles")!;
        CheckRuntimeMain.myPlayer = 7; CheckRuntimeMain.netMode = 0; CheckRuntimeMain.gameMenu = false;
        var player = new CheckRuntimePlayer { whoAmI = 7 };
        Check(0, player, default);
        foreach (int value in new[] { -1, 0, 1, 15, 100, 101, int.MaxValue })
        {
            setting.SetValue(null, value);
            Check(Math.Clamp(value, 0, 100), player, default);
        }
        setting.SetValue(null, 15);
        Check(0, null, default);
        Check(0, new CheckRuntimePlayer { whoAmI = 8 }, default);
        CheckRuntimeMain.gameMenu = true; Check(0, player, default); CheckRuntimeMain.gameMenu = false;
        foreach (int mode in new[] { 1, 2 }) { CheckRuntimeMain.netMode = mode; Check(0, player, default); }
        CheckRuntimeMain.netMode = 0;
        Check(0, player, new() { OverrideXReach = 0 });
        Check(0, player, new() { OverrideXReach = 50 });
        Check(0, player, new() { OverrideYReach = 0 });
        Check(0, player, new() { OverrideYReach = 50 });
        Check(15, player, default);
        setting.SetValue(null, 0); Check(0, player, default);

        void Check(int expected, CheckRuntimePlayer? target, CheckRuntimeSettings settings)
        {
            int observed = (int)call.Invoke(null, [target, settings])!;
            if (observed != expected) throw new InvalidOperationException($"Injected hook returned {observed}; expected {expected}.");
        }
        FieldReference Field(FieldReference field)
        {
            if (field.DeclaringType.FullName == "TrainerStudio.TerrariaRange" && field.Name == "ExtraTiles") return extra;
            Type owner = field.DeclaringType.FullName switch
            {
                "Terraria.Main" => typeof(CheckRuntimeMain),
                "Terraria.Entity" => typeof(CheckRuntimePlayer),
                "Terraria.DataStructures.TileReachCheckSettings" => typeof(CheckRuntimeSettings),
                _ => throw new InvalidOperationException("Unexpected hook field dependency: " + field.FullName)
            };
            var target = owner.GetField(field.Name) ?? throw new InvalidOperationException("Fixture field missing: " + field.Name);
            return module.ImportReference(target);
        }
    }
}

public static class CheckRuntimeMain
{
    public static int myPlayer;
    public static int netMode;
    public static bool gameMenu;
}

public sealed class CheckRuntimePlayer
{
    public int whoAmI;
}

public struct CheckRuntimeSettings
{
    public int? OverrideXReach;
    public int? OverrideYReach;
}
