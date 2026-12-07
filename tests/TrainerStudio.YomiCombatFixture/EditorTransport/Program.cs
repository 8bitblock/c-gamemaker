using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

if (args.Length != 1) throw new ArgumentException("Supply the prepared live test directory.");
var run = Path.GetFullPath(args[0]);
using var publication = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "publication.json")));
using var target = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "target.json")));
var reader = publication.RootElement;
var clientPath = reader.GetProperty("client").GetString()!;
var companion = reader.GetProperty("companion").GetString()!;
var hostLibraries = new DirectoryInfo(AppContext.BaseDirectory);
while (hostLibraries != null && !Directory.Exists(Path.Combine(hostLibraries.FullName, "artifacts", "current")))
    hostLibraries = hostLibraries.Parent;
var packagedLibraries = hostLibraries is null ? "" : Path.Combine(hostLibraries.FullName, "artifacts", "current", "launcher", "resources", "host");
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var path = Path.Combine(packagedLibraries, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(clientPath);
var type = assembly.GetType("YomiPractice.Maker.YomiClient", throwOnError: true)!;
var client = Activator.CreateInstance(type, target.RootElement.GetProperty("processId").GetInt32(), companion);
var command = type.GetMethod("CombatAsync") ?? throw new MissingMethodException("CombatAsync is absent from the published client.");
string? line;
while ((line = Console.ReadLine()) != null)
{
    try
    {
        using var request = JsonDocument.Parse(line);
        var task = (Task<JsonElement>)command.Invoke(client, [request.RootElement.Clone(), CancellationToken.None])!;
        var result = await task;
        Console.WriteLine(JsonSerializer.Serialize(new { result }));
    }
    catch (Exception error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { error = error.GetBaseException().Message }));
    }
}
