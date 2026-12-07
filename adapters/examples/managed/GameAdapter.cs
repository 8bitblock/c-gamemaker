using System.Globalization;
using System.Reflection;
using System.Text.Json;
using TrainerStudio.AdapterSdk;
using TrainerStudio.Core;

// This starter binds to the included cooperative test game. Replace these named
// bindings with the selected game's verified API and update-thread integration.
public sealed class GameAdapter : IGameAdapter
{
    private readonly MethodInfo execute;
    public GameAdapter(Type gameLoop) => execute = gameLoop.GetMethod("Execute") ?? throw new MissingMethodException("Fixture game API is missing.");
    public IReadOnlyList<AdapterCollection> Collections => [new("entities", "Example entities")];
    public AdapterCallResult Execute(string command, IReadOnlyDictionary<string,string> arguments)
    {
        var json = (string)execute.Invoke(null, [command, JsonSerializer.Serialize(arguments)])!;
        return JsonSerializer.Deserialize<AdapterCallResult>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
    public AdapterCallResult Browse(string collection, int offset, int count) => Execute("$browse", new Dictionary<string,string>
        { ["collection"] = collection, ["offset"] = offset.ToString(CultureInfo.InvariantCulture), ["count"] = count.ToString(CultureInfo.InvariantCulture) });
    public static async Task Connect(AdapterDefinition definition)
    {
        for (int attempt=0; attempt<600; attempt++)
        {
            var game = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("AdapterFixture.GameLoop")).FirstOrDefault(type => type is not null);
            if (game is not null)
            {
                var server = new AdapterServer(definition,new GameAdapter(game));
                game.GetField("AdapterTick")!.SetValue(null, (Action)server.Pump);
                AppDomain.CurrentDomain.ProcessExit += (_,_)=>server.Dispose();
                return;
            }
            await Task.Delay(50);
        }
        throw new InvalidOperationException("The target has no cooperative AdapterFixture.GameLoop. Supply this game's own dispatcher binding.");
    }
}
