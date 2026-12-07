using System.IO;
using TrainerStudio.Core;
namespace TrainerStudio.App.Services;

public static class AdapterSampleBuilder
{
    public static async Task<string> BuildAsync(AdapterDefinition adapter,string destination,string? unityEditor,Action<string>? log,CancellationToken cancellation)
    {
        Directory.CreateDirectory(destination);
        if(adapter.Runtime==AdapterRuntime.CoreClr)
        {
            Copy(Path.Combine(AdapterBuildService.Resources,"examples/managed/Fixture"),destination);
            await File.WriteAllTextAsync(Path.Combine(destination,"Directory.Build.props"),"<Project><PropertyGroup><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><LangVersion>latest</LangVersion></PropertyGroup></Project>",cancellation);
            await AdapterBuildService.RunAsync("dotnet",["build",Path.Combine(destination,"AdapterFixture.csproj"),"-c","Release","-o",Path.Combine(destination,"player")],destination,log,cancellation);
            return Path.Combine(destination,"player/AdapterFixture.exe");
        }
        if(adapter.Runtime==AdapterRuntime.Native)
        {
            Copy(Path.Combine(AdapterBuildService.Resources,"sdk/native"),Path.Combine(destination,"sdk/native"));
            Copy(Path.Combine(AdapterBuildService.Resources,"examples/native"),Path.Combine(destination,"examples/native"));
            string nativeBuild=Path.Combine(Path.GetTempPath(),"ts-sample-"+Guid.NewGuid().ToString("N")[..8]);
            try
            {
                await AdapterBuildService.RunAsync("cmake",["-S",Path.Combine(destination,"examples/native"),"-B",nativeBuild,"-G","Visual Studio 17 2022","-A","x64"],destination,log,cancellation);
                await AdapterBuildService.RunAsync("cmake",["--build",nativeBuild,"--config","Release"],destination,log,cancellation);
                string player=Path.Combine(destination,"player/AdapterNativeFixture.exe");Directory.CreateDirectory(Path.GetDirectoryName(player)!);
                File.Copy(Path.Combine(nativeBuild,"Release/AdapterNativeFixture.exe"),player);return player;
            }
            finally
            {
                if(Directory.Exists(nativeBuild)&&Path.GetDirectoryName(Path.GetFullPath(nativeBuild))==Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
                    try{Directory.Delete(nativeBuild,true);}catch(IOException){log?.Invoke("Temporary compiler files remain: "+nativeBuild);}
            }
        }
        if(string.IsNullOrWhiteSpace(unityEditor)||!File.Exists(unityEditor))throw new FileNotFoundException("A licensed Unity Editor with Windows IL2CPP Build Support is required to compile and verify this sample.");
        string project=Path.Combine(destination,"UnityProject");Directory.CreateDirectory(Path.Combine(project,"ProjectSettings"));
        foreach(var file in adapter.Sources.Where(file=>file.Name.StartsWith("Assets/",StringComparison.Ordinal)))
        {string path=AdapterAssetStore.AssetPath(project,file.Name);Directory.CreateDirectory(Path.GetDirectoryName(path)!);await File.WriteAllTextAsync(path,file.Content,cancellation);}
        string output=Path.Combine(destination,"player/AdapterUnityExample.exe");
        await AdapterBuildService.RunAsync(unityEditor,["-batchmode","-quit","-projectPath",project,"-buildTarget","Win64","-executeMethod","TrainerAdapterBuild.Build","-trainerOutput",output,"-logFile","-"],destination,log,cancellation);
        if(!File.Exists(output)||!File.Exists(Path.Combine(Path.GetDirectoryName(output)!,"GameAssembly.dll")))throw new IOException("Unity did not produce an IL2CPP player. Check licensing and Windows IL2CPP Build Support in the build output.");
        return output;
    }
    private static void Copy(string source,string destination)
    {
        Directory.CreateDirectory(destination);
        foreach(string file in Directory.GetFiles(source,"*",SearchOption.AllDirectories))
        {
            string relative=Path.GetRelativePath(source,file);if(relative.Split(Path.DirectorySeparatorChar).Any(part=>part is "bin" or "obj" or "build"))continue;
            string target=Path.Combine(destination,relative);Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(file,target,false);
        }
    }
}
