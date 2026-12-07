using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record AdapterBuildResult(AdapterDefinition Adapter, IReadOnlyList<ScriptDiagnostic> Diagnostics);
public static class AdapterBuildService
{
    private const string StartupSource="""
        public static class StartupHook
        {
            public static void Initialize()
            {
                if (!System.Environment.Is64BitProcess) return;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        var folder = System.IO.Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
                        var definition = System.Text.Json.JsonSerializer.Deserialize<TrainerStudio.Core.AdapterDefinition>(System.IO.File.ReadAllText(System.IO.Path.Combine(folder,"adapter.json")),TrainerStudio.Core.JsonDefaults.Options)!;
                        if(System.Environment.GetEnvironmentVariable("TRAINERSTUDIO_ADAPTER_ID") != definition.Id.ToString("D")) return;
                        await GameAdapter.Connect(definition);
                    }
                    catch(System.Exception error) { System.Diagnostics.Trace.WriteLine("Trainer adapter: " + error); }
                });
            }
        }
        """;
    public static string Resources => Path.Combine(AppContext.BaseDirectory, "adapter-resources");
    public static AdapterDefinition Starter(AdapterRuntime runtime)
    {
        var adapter = new AdapterDefinition { Name = runtime + " example adapter", Runtime = runtime, Commands = ExampleCommands() };
        foreach(var command in adapter.Commands)command.Results=ExampleResults();
        adapter.Sources.Add(new(runtime == AdapterRuntime.CoreClr ? "GameAdapter.cs" : "adapter.cpp", File.ReadAllText(Path.Combine(Resources,
            runtime == AdapterRuntime.CoreClr ? "examples/managed/GameAdapter.cs" : "sdk/native/adapter.cpp"))));
        if (runtime == AdapterRuntime.UnityIl2Cpp)
            foreach (string name in new[] { "Assets/TrainerAdapterExample.cs", "Assets/Editor/TrainerAdapterBuild.cs" })
                adapter.Sources.Add(new(name, File.ReadAllText(Path.Combine(Resources,"examples/unity",name))));
        return adapter;
    }
    public static List<AdapterCommandDefinition> ExampleCommands() =>
    [
        new() { Id="inspect", Name="Inspect example game", Description="Read the sample game's current state." },
        new() { Id="addMoney", Name="Add money", Mutates=true, Arguments=[new() {Key="amount",Label="Amount",Kind=AdapterArgumentKind.Integer,DefaultValue="10",Minimum="-100000",Maximum="100000"}] },
        new() { Id="spawn", Name="Spawn example entities", Mutates=true, Arguments=[new(){Key="count",Label="Count",Kind=AdapterArgumentKind.Integer,DefaultValue="1",Minimum="1",Maximum="20"}] },
        new() { Id="teleport",Name="Move example entity",Mutates=true,Arguments=[new(){Key="entity",Label="Entity ID",Kind=AdapterArgumentKind.Text,DefaultValue="player"},
            new(){Key="x",Label="X",Kind=AdapterArgumentKind.Number,DefaultValue="0",Minimum="-10000",Maximum="10000"},
            new(){Key="y",Label="Y",Kind=AdapterArgumentKind.Number,DefaultValue="0",Minimum="-10000",Maximum="10000"},
            new(){Key="z",Label="Z",Kind=AdapterArgumentKind.Number,DefaultValue="0",Minimum="-10000",Maximum="10000"}] }
    ];
    public static List<AdapterArgumentDefinition> ExampleResults()=>
    [
        new(){Key="money",Label="Money",Kind=AdapterArgumentKind.Integer,NumericType=ValueKind.Int32},
        new(){Key="entityCount",Label="Entity count",Kind=AdapterArgumentKind.Integer,Minimum="1",NumericType=ValueKind.Int32},
        new(){Key="x",Label="Player X",Kind=AdapterArgumentKind.Number,NumericType=ValueKind.Float64},
        new(){Key="y",Label="Player Y",Kind=AdapterArgumentKind.Number,NumericType=ValueKind.Float64},
        new(){Key="z",Label="Player Z",Kind=AdapterArgumentKind.Number,NumericType=ValueKind.Float64}
    ];
    public static async Task<AdapterBuildResult> BuildAsync(AdapterDefinition source, string targetExecutable, string destinationRoot,
        Action<string>? log = null, CancellationToken cancellation = default)
    {
        var adapter = JsonSerializer.Deserialize<AdapterDefinition>(JsonSerializer.Serialize(source,JsonDefaults.Options),JsonDefaults.Options)!;
        AdapterValidation.Validate(adapter);
        if (!File.Exists(targetExecutable)) throw new FileNotFoundException("Choose the target executable before binding this adapter.",targetExecutable);
        adapter.ExpectedTargetSha256 = await BuildFingerprint.ComputeAsync(targetExecutable);
        var modules = adapter.RequiredModules.Select(module=>module.RelativePath).Concat(new[] { Path.GetFileName(targetExecutable),Path.GetFileName(Path.ChangeExtension(targetExecutable,".dll")),"GameAssembly.dll","UnityPlayer.dll" }).Distinct(StringComparer.OrdinalIgnoreCase);
        adapter.RequiredModules = [];
        foreach(string relative in modules)
        {
            string file = AdapterAssetStore.AssetPath(Path.GetDirectoryName(Path.GetFullPath(targetExecutable))!,relative);
            if(File.Exists(file)) { await using var stream = File.OpenRead(file); adapter.RequiredModules.Add(new(relative,Convert.ToHexString(await SHA256.HashDataAsync(stream,cancellation)))); }
        }
        string directory=Path.Combine(Path.GetFullPath(destinationRoot),adapter.Id.ToString("N"),Guid.NewGuid().ToString("N"));
        string project=Path.Combine(directory,"source"),output=Path.Combine(directory,"assets");Directory.CreateDirectory(project);Directory.CreateDirectory(output);
        foreach(var file in adapter.Sources) {string path=AdapterAssetStore.AssetPath(project,file.Name);Directory.CreateDirectory(Path.GetDirectoryName(path)!);await File.WriteAllTextAsync(path,file.Content,cancellation);}
        IReadOnlyList<ScriptDiagnostic> diagnostics=[];
        if(adapter.Runtime==AdapterRuntime.CoreClr)
        {
            log?.Invoke("Compiling the adapter against .NET 8 reference assemblies…");
            string sdk=File.ReadAllText(Path.Combine(Resources,"sdk/managed/AdapterSdk.cs"));
            string contracts=File.ReadAllText(Path.Combine(Resources,"AdapterContracts.cs"));
            var trees=adapter.Sources.Where(file=>file.Name.EndsWith(".cs",StringComparison.OrdinalIgnoreCase)).Select(file=>CSharpSyntaxTree.ParseText(file.Content,new CSharpParseOptions(LanguageVersion.CSharp12),file.Name,Encoding.UTF8,cancellation)).ToList();
            foreach(var file in new[]{new AdapterSourceFile("AdapterSdk.cs",sdk),new("AdapterContracts.cs",contracts),new("StartupHook.cs",StartupSource),new("GlobalUsings.cs","global using System; global using System.IO; global using System.Collections.Generic; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;")})
                trees.Add(CSharpSyntaxTree.ParseText(file.Content,new CSharpParseOptions(LanguageVersion.CSharp12),file.Name,Encoding.UTF8,cancellation));
            var references=Directory.GetFiles(ReferenceDirectory(),"*.dll").Select(path=>MetadataReference.CreateFromFile(path));
            var compilation=CSharpCompilation.Create("TrainerStudio.Adapter."+adapter.Id.ToString("N"),trees,references,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,optimizationLevel:OptimizationLevel.Release,platform:Platform.X64,nullableContextOptions:NullableContextOptions.Enable,deterministic:true));
            using var pe=new MemoryStream();using var pdb=new MemoryStream();
            var result=compilation.Emit(pe,pdb,options:new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat:Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb),cancellationToken:cancellation);
            diagnostics=result.Diagnostics.Where(item=>item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).Select(item=>{var line=item.Location.GetLineSpan();return new ScriptDiagnostic(item.Severity.ToString(),line.Path+": "+item.GetMessage(),line.StartLinePosition.Line+1,line.StartLinePosition.Character+1);}).ToArray();
            foreach(var diagnostic in diagnostics)log?.Invoke($"{diagnostic.Severity}: {diagnostic.Message} ({diagnostic.Line},{diagnostic.Column})");
            if(!result.Success)throw new InvalidOperationException("Adapter compilation failed. Fix the diagnostics and build again.");
            await File.WriteAllBytesAsync(Path.Combine(output,"TrainerStudioAdapter.dll"),pe.ToArray(),cancellation);
            await File.WriteAllBytesAsync(Path.Combine(output,"TrainerStudioAdapter.pdb"),pdb.ToArray(),cancellation);
        }
        else
        {
            foreach(string filename in new[]{"trainer_adapter.hpp","trainer_adapter.cpp"})
                File.Copy(Path.Combine(Resources,"sdk/native",filename),Path.Combine(project,filename),overwrite:false);
            await File.WriteAllTextAsync(Path.Combine(project,"CMakeLists.txt"),NativeProject(adapter),cancellation);
            // MSVC's file tracker still has short-path limits even when .NET supports long paths.
            string nativeBuild=Path.Combine(Path.GetTempPath(),"ts-adapter-"+Guid.NewGuid().ToString("N")[..8]);
            try
            {
                await RunAsync("cmake",["-S",project,"-B",nativeBuild,"-G","Visual Studio 17 2022","-A","x64"],directory,log,cancellation);
                await RunAsync("cmake",["--build",nativeBuild,"--config","Release"],directory,log,cancellation);
                File.Copy(Path.Combine(nativeBuild,"Release/TrainerStudioAdapter.dll"),Path.Combine(output,"TrainerStudioAdapter.dll"));
            }
            finally
            {
                if(Directory.Exists(nativeBuild)&&Path.GetDirectoryName(Path.GetFullPath(nativeBuild))==Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
                    try{Directory.Delete(nativeBuild,true);}catch(IOException){log?.Invoke("Temporary compiler files remain: "+nativeBuild);}
            }
        }
        // Metadata is carried beside the DLL. It is inspected, not executed, by the Maker.
        var manifest=adapter with {Sources=[],Assets=[],AssetRoot="",EntryPoint="",BuiltSourceSha256="",LaunchEnabled=false};
        await File.WriteAllTextAsync(Path.Combine(output,"adapter.json"),JsonSerializer.Serialize(manifest,JsonDefaults.Options),cancellation);
        adapter.AssetRoot=output;adapter.EntryPoint="TrainerStudioAdapter.dll";adapter.BuiltSourceSha256=AdapterValidation.SourceHash(adapter);adapter.Assets=[];
        foreach(string file in Directory.GetFiles(output)) {await using var stream=File.OpenRead(file);adapter.Assets.Add(new(Path.GetFileName(file),Convert.ToHexString(await SHA256.HashDataAsync(stream,cancellation))));}
        AdapterAssetStore.Verify(adapter);log?.Invoke("Build succeeded. The adapter is bound to this exact target build; no game action ran.");
        return new(adapter,diagnostics);
    }
    public static string ReferenceDirectory()
    {
        string bundled=Path.Combine(Resources,"references/net8.0");if(File.Exists(Path.Combine(bundled,"System.Runtime.dll")))return bundled;
        string packs=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet/packs/Microsoft.NETCore.App.Ref");
        string? installed=Directory.Exists(packs)?Directory.GetDirectories(packs,"8.*").OrderByDescending(path=>Version.Parse(Path.GetFileName(path))).Select(path=>Path.Combine(path,"ref/net8.0")).FirstOrDefault(path=>File.Exists(Path.Combine(path,"System.Runtime.dll"))):null;
        return installed??throw new FileNotFoundException("The .NET 8 reference pack is missing. Use the complete portable Maker package or install the .NET 8 SDK, then build again.");
    }
    public static async Task ExportSourcesAsync(AdapterDefinition adapter,string destination,CancellationToken cancellation=default)
    {
        AdapterValidation.Validate(adapter);Directory.CreateDirectory(destination);
        foreach(var file in adapter.Sources){string path=AdapterAssetStore.AssetPath(destination,file.Name);Directory.CreateDirectory(Path.GetDirectoryName(path)!);await File.WriteAllTextAsync(path,file.Content,cancellation);}
        foreach(string file in Directory.GetFiles(Path.Combine(Resources,adapter.Runtime==AdapterRuntime.CoreClr?"sdk/managed":"sdk/native")))
            if(Path.GetExtension(file) is ".cs" or ".cpp" or ".hpp" || Path.GetFileName(file)=="CMakeLists.txt")
            {string path=Path.Combine(destination,Path.GetFileName(file));if(!File.Exists(path))File.Copy(file,path);}
        if(adapter.Runtime==AdapterRuntime.CoreClr)
        {
            File.Copy(Path.Combine(Resources,"AdapterContracts.cs"),Path.Combine(destination,"AdapterContracts.cs"),overwrite:true);
            await File.WriteAllTextAsync(Path.Combine(destination,"StartupHook.cs"),StartupSource,cancellation);
            await File.WriteAllTextAsync(Path.Combine(destination,"Adapter.csproj"),"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><PlatformTarget>x64</PlatformTarget><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><LangVersion>12</LangVersion><AssemblyName>TrainerStudioAdapter</AssemblyName></PropertyGroup><ItemGroup><None Update=\"adapter.json\" CopyToOutputDirectory=\"PreserveNewest\" /></ItemGroup></Project>",cancellation);
        }
        else await File.WriteAllTextAsync(Path.Combine(destination,"CMakeLists.txt"),NativeProject(adapter),cancellation);
        await File.WriteAllTextAsync(Path.Combine(destination,"adapter.json"),JsonSerializer.Serialize(adapter with{Sources=[],Assets=[],AssetRoot="",EntryPoint="",BuiltSourceSha256="",LaunchEnabled=false},JsonDefaults.Options),cancellation);
        await File.WriteAllTextAsync(Path.Combine(destination,"README.txt"),"Trainer Studio adapter SDK project\n\nManaged: dotnet build Adapter.csproj -c Release. Native: cmake -S . -B build -G \"Visual Studio 17 2022\" -A x64, then cmake --build build --config Release. Keep adapter.json beside the DLL.\n\nThe example adapter binds to the cooperative sample game. Integrate the dispatcher with your game's update thread before using it elsewhere. Maker can compile, inspect and package adapters; it does not infer game methods. Native/IL2CPP integration supports x64. Unity examples need a licensed Editor with Windows IL2CPP Build Support.\n\nBuilds never launch games or execute actions. Runtime requests use the selected process identity, deadlines and explicit command definitions. A timed-out action is never retried automatically and earlier game changes are not rolled back.\n",cancellation);
        await File.WriteAllTextAsync(Path.Combine(destination,"adapter.definition.json"),JsonSerializer.Serialize(adapter,new JsonSerializerOptions(JsonDefaults.Options){WriteIndented=true}),cancellation);
    }
    public static async Task RunAsync(string executable,IEnumerable<string> arguments,string directory,Action<string>? log,CancellationToken cancellation)
    {
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=directory,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string argument in arguments)start.ArgumentList.Add(argument);
        using var process=new Process{StartInfo=start};
        try{if(!process.Start())throw new IOException("Build tool could not start.");}
        catch(System.ComponentModel.Win32Exception ex){throw new InvalidOperationException($"Build tool '{executable}' is unavailable. Install/configure its SDK and build again.",ex);}
        using var registration=cancellation.Register(()=>{try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception error){log?.Invoke("Compiler stop: "+error.Message);} });
        async Task Read(StreamReader reader){while(await reader.ReadLineAsync(cancellation) is {} line)log?.Invoke(line);}
        try{await Task.WhenAll(Read(process.StandardOutput),Read(process.StandardError),process.WaitForExitAsync(cancellation));}
        finally
        {
            if(cancellation.IsCancellationRequested)
            {
                try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException)when(process.HasExited){}
                await process.WaitForExitAsync();
            }
        }
        cancellation.ThrowIfCancellationRequested();if(process.ExitCode!=0)throw new InvalidOperationException($"{Path.GetFileName(executable)} failed with exit code {process.ExitCode}. See the build output.");
    }
    private static string NativeProject(AdapterDefinition adapter)
    {
        var sources=adapter.Sources.Where(file=>Path.GetExtension(file.Name).ToLowerInvariant() is ".c" or ".cc" or ".cpp" or ".cxx").Select(file=>CMakeLiteral(file.Name));
        string template=File.ReadAllText(Path.Combine(Resources,"sdk/native/CMakeLists.txt"));
        return template.Replace("LANGUAGES CXX","LANGUAGES CXX C",StringComparison.Ordinal).Replace("trainer_adapter.cpp adapter.cpp","trainer_adapter.cpp "+string.Join(" ",sources),StringComparison.Ordinal);
    }
    private static string CMakeLiteral(string value)
    {
        string equals="";while(value.Contains("]"+equals+"]",StringComparison.Ordinal))equals+="=";
        return "["+equals+"["+value+"]"+equals+"]";
    }
}
