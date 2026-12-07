using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;

if(args.Length!=4)throw new ArgumentException("Usage: Packager <game-executable> <built-dll> <adapter-source-directory> <output-directory>");
string executable=Path.GetFullPath(args[0]),dll=Path.GetFullPath(args[1]),source=Path.GetFullPath(args[2]),output=Path.GetFullPath(args[3]);
const string expected="D1CDE7711D0E22CD2C2BEC1F6517232813CE353B9DC1BCB876C2FC1C452154E7";
if(!Path.GetFileName(executable).Equals("BloonsTD6.exe",StringComparison.OrdinalIgnoreCase)||await BuildFingerprint.ComputeAsync(executable)!=expected)
    throw new InvalidOperationException("The game build differs from the inspected adapter build. Update runtime evidence and source guards before rebuilding.");
if(Directory.Exists(output)&&Directory.EnumerateFileSystemEntries(output).Any())throw new InvalidOperationException("Use a new or empty adapter output directory.");
Directory.CreateDirectory(output);
AdapterArgumentDefinition Number(string key,string label,string minimum="",string maximum="",string value="")=>new(){Key=key,Label=label,Kind=AdapterArgumentKind.Number,NumericType=ValueKind.Float64,Minimum=minimum,Maximum=maximum,DefaultValue=value};
var adapter=new AdapterDefinition
{
    Id=Guid.Parse("12fd343e-9534-4b6f-94d2-08046875cfab"),Name="Bloons TD6 match adapter",Runtime=AdapterRuntime.UnityIl2Cpp,
    ExpectedTargetSha256=expected,AssetRoot=output,EntryPoint="TrainerStudio.BloonsTD6.Adapter.dll",LaunchEnabled=false,
    Commands=[
        new(){Id="inspect",Name="Inspect match",Description="Read cash, lives, and shield through the current single-player match's game methods.",Results=[Number("cash","Cash"),Number("lives","Lives"),Number("shield","Shield")]},
        new(){Id="add-cash",Name="Add match cash",Mutates=true,Description="Add to the active player's cash through SetCash. The resulting cash must stay within 0..1000000.",Arguments=[Number("amount","Amount","0","100000","100")],Results=[Number("cash","Cash")]},
        new(){Id="set-cash",Name="Set match cash",Mutates=true,Description="Set the active player's match cash through the game API.",Arguments=[Number("cash","Cash","0","1000000","100")],Results=[Number("cash","Cash")]},
        new(){Id="set-lives",Name="Set match lives",Mutates=true,Description="Use the game's SetSandboxHealth method. Setting above the previous maximum also raises maximum match health. Native Single precision is reported as Float64.",Arguments=[Number("lives","Lives","1","10000","200")],Results=[Number("lives","Lives")]},
        new(){Id="diagnostics",Name="Adapter readiness",Description="Read the verified build and dispatch thread identity.",Results=[new(){Key="state",Label="State",Kind=AdapterArgumentKind.Text},new(){Key="build",Label="Build",Kind=AdapterArgumentKind.Text},new(){Key="mainThread",Label="Main thread",Kind=AdapterArgumentKind.Text}]}
    ]
};
foreach(string relative in new[]{"BloonsTD6.exe","UnityPlayer.dll","GameAssembly.dll"})
{
    using var file=File.OpenRead(Path.Combine(Path.GetDirectoryName(executable)!,relative));
    adapter.RequiredModules.Add(new(relative,Convert.ToHexString(SHA256.HashData(file))));
}
foreach(string file in Directory.GetFiles(source,"*",SearchOption.AllDirectories).OrderBy(x=>x,StringComparer.Ordinal))
{
    string relative=Path.GetRelativePath(source,file).Replace('\\','/');
    if(relative.Split('/').Any(part=>part is "bin" or "obj" or "out" or "Packager" or "tests" or "build")||
        !(relative.EndsWith(".cpp")||relative.EndsWith(".hpp")||relative.EndsWith(".c")||relative.EndsWith(".h")||relative.EndsWith("LICENSE.txt")||relative is "CMakeLists.txt" or "build_profile.hpp" or "vendor/README.md"))continue;
    adapter.Sources.Add(new(relative,File.ReadAllText(file)));
}
adapter.BuiltSourceSha256=AdapterValidation.SourceHash(adapter);
var manifest=adapter with {Sources=[],Assets=[],AssetRoot="",EntryPoint="",BuiltSourceSha256="",LaunchEnabled=false};
File.Copy(dll,Path.Combine(output,adapter.EntryPoint));
await File.WriteAllTextAsync(Path.Combine(output,"adapter.json"),JsonSerializer.Serialize(manifest,JsonDefaults.Options));
foreach(string file in Directory.GetFiles(output)) {using var stream=File.OpenRead(file);adapter.Assets.Add(new(Path.GetFileName(file),Convert.ToHexString(SHA256.HashData(stream))));}
AdapterAssetStore.Verify(adapter);
string definition=Path.Combine(output,"adapter.definition.json");await File.WriteAllTextAsync(definition,JsonSerializer.Serialize(adapter,JsonDefaults.Options));
Console.WriteLine(JsonSerializer.Serialize(new{Definition=definition,adapter.Id,adapter.ExpectedTargetSha256,adapter.BuiltSourceSha256,adapter.Assets,LoadedIntoGame=false},JsonDefaults.Options));
