using System.ComponentModel;
using System.Text.Json;
using BloonsTD6.Loader;
using TrainerStudio.Core;

if (args is ["--help"] or ["help"])
{
    Console.WriteLine(LoaderOptions.Usage);
    return 0;
}
try
{
    var options = LoaderOptions.Parse(args);
    var result = await LoaderRunner.LoadAsync(options);
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }));
    return 0;
}
catch (LoaderUncertainException ex)
{
    Console.Error.WriteLine("UNCERTAIN: " + ex.Message);
    return 3;
}
catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException or BadImageFormatException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
