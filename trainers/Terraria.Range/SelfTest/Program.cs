using System.Globalization;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis.Scripting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TrainerStudio.Core;
using TrainerStudio.ScriptWorker;
using TrainerStudio.TerrariaRange.Patching;

if (args is ["--broker", var probePath, var gamePath, var workerPath, var resultsPath])
{
    await BrokerIntegration.RunAsync(probePath, gamePath, workerPath, resultsPath);
    return;
}

int passed = 0;
Run("helper reads the injected setting", () =>
{
    var api = new CheckApi(new() { ExtraTiles = 23 });
    Check(new TerrariaPlayerRange(api).ExtraTiles == 23, "Getter returned the wrong value.");
    Check(api.Requests.Count == 1 && api.Requests[0].Operation == ManagedFieldOperation.Read, "Getter must issue one read.");
    CheckRecipe(api.Requests.Single());
});
Run("On and Off each issue one checked write", () =>
{
    var api = new CheckApi(); var helper = new TerrariaPlayerRange(api);
    helper.ExtraTiles = 15;
    Check(api.State.ExtraTiles == 15 && api.Writes == 1, "On did not write 15 once.");
    helper.ExtraTiles = 0;
    Check(api.State.ExtraTiles == 0 && api.Writes == 2, "Off did not write 0 once.");
    foreach (var request in api.Requests) CheckRecipe(request);
});
Run("setter validates bounds before contacting the game", () =>
{
    var api = new CheckApi(); var helper = new TerrariaPlayerRange(api);
    Throws<ArgumentOutOfRangeException>(() => helper.ExtraTiles = -1);
    Throws<ArgumentOutOfRangeException>(() => helper.ExtraTiles = 101);
    Check(api.Requests.Count == 0, "Invalid input reached the game API.");
    helper.Set(100);
    Check(api.State.ExtraTiles == 100, "Upper bound was rejected.");
});
Run("cancelled scripts issue no reads or writes", () =>
{
    using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
    var api = new CheckApi(cancellation: cancellation.Token); var helper = new TerrariaPlayerRange(api);
    Throws<OperationCanceledException>(() => helper.ExtraTiles = 15);
    Throws<OperationCanceledException>(() => _ = helper.ExtraTiles);
    Check(api.Requests.Count == 0, "Cancellation did not stop the request.");
});
Run("broker refusal propagates without changing the setting", () =>
{
    var api = new CheckApi { RefuseWrites = true };
    Throws<InvalidOperationException>(() => new TerrariaPlayerRange(api).ExtraTiles = 15);
    Check(api.State.ExtraTiles == 0 && api.Writes == 0, "Refused write changed the setting.");
});
Run("invalid existing setting is rejected by managed bounds", () =>
{
    var api = new CheckApi(new() { ExtraTiles = 999 });
    Throws<ArgumentOutOfRangeException>(() => new TerrariaPlayerRange(api).ExtraTiles = 15);
    Check(api.State.ExtraTiles == 999 && api.Writes == 0, "Out-of-bounds value was overwritten.");
});
Run("constructor rejects a missing game API", () => Throws<ArgumentNullException>(() => _ = new TerrariaPlayerRange(null!)));

string helperDll = typeof(TerrariaPlayerRange).Assembly.Location;
string helperSha = Hash(helperDll);
var context = new ScriptAssetContext([new ProjectFile
{
    RelativePath = "helpers/" + helperSha.ToLowerInvariant() + "/Terraria.Range.Client.dll",
    StoredPath = helperDll, Sha256 = helperSha, Size = new FileInfo(helperDll).Length
}], Strict: true);
string reference = "#r \"trainer-helper:" + helperSha.ToLowerInvariant() + "\"\n";
var options = ScriptOptions.Default.AddReferences(typeof(CheckApi).Assembly, typeof(AddressRecipe).Assembly)
    .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
using (var compiler = new ScriptCompilationCache(options, typeof(CheckApi)))
{
    var state = new CheckGameState();
    foreach (int value in new[] { 15, 0 })
    {
        string script = reference + "Cancellation.ThrowIfCancellationRequested();\nvar range = new TerrariaPlayerRange(Api);\nrange.ExtraTiles = " + value + ";\n";
        using var compiled = compiler.GetOrCompile(script, context);
        Check(compiled.Result.Success, "Script compilation failed: " + string.Join("; ", compiled.Result.Diagnostics.Select(item => item.Message)));
        var globals = new CheckApi(state);
        await compiled.Script.RunAsync(globals);
        Check(state.ExtraTiles == value && globals.Writes == 1, "Compiled script did not perform exactly one requested write.");
    }
    Pass("portable On/Off scripts compile and execute against the actual helper DLL with fresh globals");
}

if (args.Length > 0)
{
    string source = Path.GetFullPath(args[0]);
    string outputFolder = args.Length > 1 ? Path.GetFullPath(args[1]) :
        Path.Combine(Path.GetTempPath(), "TrainerStudio.TerrariaRange.Tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(outputFolder);
    string output = Path.Combine(outputFolder, "Terraria.exe");
    string before = Hash(source);
    _ = RangePatcher.Inspect(source);
    Check(before.Equals(RangePatcher.SupportedSourceSha256, StringComparison.OrdinalIgnoreCase), "Fixture is not the supported game build.");
    var result = RangePatcher.Patch(source, output);
    Check(Hash(source) == before, "Patching changed the source game.");
    Check(result.SourceSha256.Equals(before, StringComparison.OrdinalIgnoreCase), "Patcher recorded the wrong source hash.");
    Check(result.PatchedSha256.Equals(Hash(output), StringComparison.OrdinalIgnoreCase), "Patcher recorded the wrong output hash.");
    Check(Hash(output) != before, "Patch produced unchanged bytes.");
    using var original = ModuleDefinition.ReadModule(source);
    using var patched = ModuleDefinition.ReadModule(output);
    Check(patched.Mvid != original.Mvid, "Patched assembly kept the original module identity.");
    var settingType = patched.Types.Single(item => item.FullName == "TrainerStudio.TerrariaRange");
    var setting = settingType.Fields.Single(item => item.Name == "ExtraTiles");
    Check(setting.IsPublic && setting.IsStatic && !setting.IsLiteral && !setting.IsInitOnly && setting.FieldType.FullName == "System.Int32", "Injected setting has the wrong shape.");
    Check(!setting.HasConstant && !settingType.Methods.Any(item => item.IsConstructor && item.IsStatic), "Setting must default to zero.");
    var settings = patched.Types.Single(item => item.FullName == "Terraria.DataStructures.TileReachCheckSettings");
    var rangeMethod = settings.Methods.Single(item => item.Name == "GetTileRegion" && item.Parameters.Count == 6);
    var hookCalls = rangeMethod.Body.Instructions.Where(item => item.OpCode.Code == Code.Call && item.Operand is MethodReference method && method.DeclaringType.FullName == settingType.FullName).ToArray();
    Check(hookCalls.Length == 1, "Expected one injected range hook.");
    var hook = (MethodReference)hookCalls[0].Operand;
    Check(hook.Name == "GetExtraTiles" && hook.ReturnType.FullName == "System.Int32", "Range hook has the wrong method shape.");
    var helper = settingType.Methods.Single(item => item.Name == "GetExtraTiles");
    var reads = helper.Body.Instructions.Where(item => item.Operand is FieldReference).Select(item => ((FieldReference)item.Operand).FullName).ToArray();
    foreach (string field in new[] { "TrainerStudio.TerrariaRange::ExtraTiles", "Terraria.Main::netMode", "Terraria.Main::gameMenu", "Terraria.Main::myPlayer" })
        Check(reads.Any(item => item.EndsWith(field, StringComparison.Ordinal)), "Hook omits required field " + field);
    Check(reads.Any(item => item.EndsWith("::whoAmI", StringComparison.Ordinal)), "Hook omits local player identity.");
    Check(!helper.Body.Instructions.Any(item => item.OpCode.Code is Code.Stfld or Code.Stsfld), "Range hook must not mutate persistent game stats.");
    Check(!patched.AssemblyReferences.Any(item => item.Name.StartsWith("Terraria.Range", StringComparison.Ordinal) || item.Name.StartsWith("TrainerStudio", StringComparison.Ordinal)), "Patch added a runtime DLL dependency.");
    Pass("real game copy has one guarded range hook, default-off setting, new MVID and no helper runtime dependency");
    HookBehaviorChecks.Run(helper);
    Pass("copied injected CIL passes offline clamp, local-player, menu, network and override guard checks");
    Throws<Exception>(() => RangePatcher.Patch(source, source));
    Check(Hash(source) == before, "Rejected in-place patch changed the Steam game.");
    Pass("in-place game patch is rejected without changing source bytes");
    Console.WriteLine("PATCHED_FIXTURE=" + output);
}
else Console.WriteLine("Game-copy checks skipped: pass the verified source Terraria.exe to exercise the patcher.");

Console.WriteLine($"PASS {passed} checks. No game process was launched or modified.");

void Run(string name, Action test) { test(); Pass(name); }
void Pass(string name) { passed++; Console.WriteLine("PASS " + name); }
static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
}
static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }
static void CheckRecipe(ManagedFieldRequest request)
{
    var recipe = request.Recipe;
    Check(recipe.Module == "Terraria.exe" && recipe.TypeName == "TrainerStudio.TerrariaRange" && recipe.StaticField == "ExtraTiles" &&
        recipe.StaticFieldType == "System.Int32" && recipe.ValueKind == ValueKind.Int32 && recipe.FieldPath.Count == 0 &&
        !recipe.IsBoolean && !recipe.IsReadOnly && request.Minimum == "0" && request.Maximum == "100", "Helper requested an unexpected game value or bounds.");
}

public sealed class CheckGameState
{
    public int ExtraTiles { get; set; }
}

public sealed class CheckApi(CheckGameState? state = null, CancellationToken cancellation = default) : ITrainerScriptApi
{
    public ITrainerScriptApi Api => this;
    public CancellationToken Cancellation => cancellation;
    public CheckGameState State { get; } = state ?? new();
    public List<ManagedFieldRequest> Requests { get; } = [];
    public int Writes { get; private set; }
    public bool RefuseWrites { get; set; }
    public ManagedFieldValue Managed(ManagedFieldRequest request)
    {
        ManagedFieldValidation.Validate(request);
        Requests.Add(request);
        string before = State.ExtraTiles.ToString(CultureInfo.InvariantCulture);
        ManagedFieldValidation.CheckBounds(request, before);
        string after = before;
        if (request.Operation != ManagedFieldOperation.Read)
        {
            if (RefuseWrites) throw new InvalidOperationException("Writes are paused.");
            if (request.Operation != ManagedFieldOperation.Set) throw new InvalidOperationException("Unexpected operation.");
            after = ManagedFieldValidation.NormalizeValue(request.Recipe, request.Value);
            ManagedFieldValidation.CheckBounds(request, after);
            State.ExtraTiles = int.Parse(after, CultureInfo.InvariantCulture);
            Writes++;
        }
        return new(after, request.Operation == ManagedFieldOperation.Read ? null : before, ValueKind.Int32, false,
            "TrainerStudio.TerrariaRange.ExtraTiles", Guid.Parse("6349a709-908c-4198-b6b5-36e566ae1ac7"));
    }
    public void Log(object? value) { }
    public void ReportState(string key, string label, string value, string? subject = null) { }
    public Task Delay(int milliseconds) => throw new InvalidOperationException("Range scripts must finish without polling.");
    public ulong Resolve(AddressRecipe recipe) => throw new InvalidOperationException("Range helper must use checked managed operations.");
    public T Read<T>(ulong address) where T : struct => throw new InvalidOperationException("Range helper must use checked managed operations.");
    public void Write<T>(ulong address, T value) where T : struct => throw new InvalidOperationException("Range helper must use checked managed operations.");
}
