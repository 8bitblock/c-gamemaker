using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

/// <summary>Opt-in installed-file coverage. This test never launches, attaches to, or writes to the game.</summary>
public sealed class NativeBtd6OfflineTests
{
    private const string FixtureVariable = "TRAINER_STUDIO_IL2CPP_FIXTURE";
    private const string VerifiedGameAssemblySha256 = "CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C";

    [NativeBtd6OfflineFact]
    public async Task InstalledBinaryRecoversThroughAppBrokerDisassemblesAndCompilesAnUnattachedInspectionHelper()
    {
        string directory = Path.GetFullPath(Environment.GetEnvironmentVariable(FixtureVariable)!);
        string binaryPath = Path.Combine(directory, "GameAssembly.dll");
        string metadataPath = Path.Combine(directory, "BloonsTD6_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        Assert.True(File.Exists(binaryPath), "The optional fixture needs GameAssembly.dll.");
        Assert.True(File.Exists(metadataPath), "The optional fixture needs BloonsTD6_Data/il2cpp_data/Metadata/global-metadata.dat.");

        var binary = await NativeBinaryRecovery.LoadAsync(binaryPath);
        Assert.Equal(NativeArchitecture.X64, binary.Architecture);
        Assert.NotEmpty(binary.Functions);
        Assert.Contains(binary.Sections, section => section.Executable);
        Assert.Contains(binary.Exports, export => export.Name == "il2cpp_domain_get");
        string unityVersion = Il2CppRecovery.DetectUnityVersion(binaryPath);
        Assert.False(string.IsNullOrWhiteSpace(unityVersion), "Unity version detection must succeed for this installed fixture.");
        var recovered = await Il2CppRecovery.LoadAsync(binaryPath, metadataPath, unityVersion);
        Assert.Equal(binary.Sha256, recovered.Catalog.BinarySha256);
        Assert.Equal(unityVersion, recovered.Catalog.UnityVersion);
        Assert.Contains(recovered.Catalog.Images, image => image.Name == "Assembly-CSharp.dll");

        var inGameSummary = Assert.Single(recovered.Catalog.Types, type => type.FullName == "Assets.Scripts.Unity.UI_New.InGame.InGame");
        var inGame = await Il2CppRecovery.RecoverTypeAsync(recovered, inGameSummary.Index);
        var instance = Assert.Single(inGame.Fields, field => field.Name == "instance");
        var bridge = Assert.Single(inGame.Fields, field => field.Name == "bridge");
        Assert.True(instance.IsStatic); Assert.False(bridge.IsStatic);
        Assert.NotNull(instance.Offset); Assert.NotNull(bridge.Offset);
        var update = Assert.Single(inGame.Methods, method => method.Name == "Update");
        Assert.True(update.Rva is > 0 and <= uint.MaxValue, "The recovered Update method needs a module RVA.");
        uint updateRva = checked((uint)update.Rva!.Value);
        var assembly = await NativeBinaryRecovery.DisassembleAsync(binary, updateRva, 96);
        Assert.Equal(binary.Sha256, assembly.Sha256);
        Assert.Equal(updateRva, assembly.StartRva);
        Assert.Contains($"RVA {updateRva:X8}", assembly.Text);
        // A bounded byte window can end midway through its final instruction; require decoded code,
        // without mistaking that expected window boundary for an invalid method.
        Assert.True(assembly.Text.Split('\n').Count(line => line.StartsWith("RVA ", StringComparison.Ordinal)) > 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, updateRva, 8));

        var konFuzeSummary = Assert.Single(recovered.Catalog.Types, type => type.FullName == "Assets.Scripts.Utils.KonFuze");
        var konFuze = await Il2CppRecovery.RecoverTypeAsync(recovered, konFuzeSummary.Index);
        var honey = Assert.Single(konFuze.Fields, field => field.Name == "honey");
        Assert.False(honey.IsStatic);
        Assert.NotNull(honey.Offset);
        Assert.Contains("NOT module RVAs or live addresses", Il2CppRecovery.FormatType(recovered, konFuze));

        // Historical offsets are asserted and used only for the exact file that supplied their evidence.
        // New game versions still exercise recovery, but must not inherit this old pointer recipe.
        if (binary.Sha256.Equals(VerifiedGameAssemblySha256, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(0xA8E250u, updateRva);
            Assert.Contains("488BC4", assembly.Text.Split('\n').First(line => line.StartsWith("RVA ", StringComparison.Ordinal))); // mov rax, rsp
            Assert.Equal(0, instance.Offset);
            Assert.Equal(192, bridge.Offset);
            Assert.Equal(ValueKind.Float64, honey.NumericKind);
            Assert.Equal(40, honey.Offset);
            var root = await NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x4F24670, 8, requireWritable: true);
            Assert.True(root.CanWrite);
            Assert.Equal(binary.Module, root.Module);
            Assert.Equal(binary.Sha256, root.Sha256);

            var recipe = new AddressRecipe
            {
                Kind = AddressKind.PointerChain, Module = binary.Module, Offset = 0x4F24670,
                PointerOffsets = [184, 0, 192, 40, 656, 40]
            };
            await NativeRecoveryBinding.ValidateRecipeAsync(binary, new TrainerControl
            {
                Name = "Offline lives inspection", Kind = ControlKind.Watch, ValueKind = ValueKind.Float64, Recipe = recipe
            });
            var helper = new TrainerHelperDefinition
            {
                ClassName = "OfflineBtd6InspectionHelper",
                Fields = [new TrainerHelperField { Name = "Lives", ValueKind = ValueKind.Float64, Recipe = recipe }]
            };
            string source = TrainerHelperGenerator.GenerateScript(helper, TrainerHelperAction.InspectAll);
            await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
            Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
            var compile = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(source));
            Assert.True(compile.Success, string.Join(Environment.NewLine, compile.Diagnostics.Select(diagnostic => diagnostic.Message)));
            Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
        }
        await Il2CppRecovery.VerifyAsync(recovered);
    }
}

public sealed class NativeBtd6OfflineFactAttribute : FactAttribute
{
    public NativeBtd6OfflineFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRAINER_STUDIO_IL2CPP_FIXTURE")))
            Skip = "Set TRAINER_STUDIO_IL2CPP_FIXTURE to a local Bloons TD 6 installation for optional offline integration coverage.";
    }
}
