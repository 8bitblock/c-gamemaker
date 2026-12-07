using System.Text.Json;
using TrainerStudio.TerrariaRange.Patching;

try
{
    object result = args switch
    {
        ["inspect", string path] => RangePatcher.Inspect(path),
        ["build", string source, string output] => RangePatcher.Patch(source, output),
        _ => throw new ArgumentException("Usage: Terraria.Range.Patcher inspect <Terraria.exe> | build <original Terraria.exe> <new output.exe>")
    };
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
