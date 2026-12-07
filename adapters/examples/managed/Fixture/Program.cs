using System.Text.Json;

namespace AdapterFixture;

public static class GameLoop
{
    public static Action? AdapterTick;
    private static readonly List<Entity> entities = [new("player", "Example player", 0, 0, 0)];
    private static int money = 100;
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private static int mainThread;
    public static void Main()
    {
        mainThread = Environment.CurrentManagedThreadId;
        Console.WriteLine("READY");
        string? pauseFile=Environment.GetEnvironmentVariable("TRAINERSTUDIO_FIXTURE_PAUSE_FILE");
        while (true) { if(!File.Exists(pauseFile))AdapterTick?.Invoke(); Thread.Sleep(16); }
    }
    public static string Execute(string command, string arguments)
    {
        if (Environment.CurrentManagedThreadId != mainThread) throw new InvalidOperationException("Action did not reach the game update thread.");
        var args = JsonSerializer.Deserialize<Dictionary<string,string>>(arguments)!;
        switch(command)
        {
            case "inspect": break;
            case "addMoney": money = checked(money + int.Parse(args["amount"])); break;
            case "spawn":
                int count = int.Parse(args["count"]);
                if (count is < 1 or > 20) throw new ArgumentException("Spawn 1–20 entities.");
                for (int i=0;i<count;i++) entities.Add(new("entity-"+entities.Count, "Example item", 0,0,0));
                break;
            case "teleport":
                int index = entities.FindIndex(entity=>entity.Id==args["entity"]);
                if(index<0) throw new ArgumentException("That entity no longer exists.");
                entities[index] = entities[index] with { X=double.Parse(args["x"],System.Globalization.CultureInfo.InvariantCulture), Y=double.Parse(args["y"],System.Globalization.CultureInfo.InvariantCulture), Z=double.Parse(args["z"],System.Globalization.CultureInfo.InvariantCulture) };
                break;
            case "$browse":
                if(args["collection"]!="entities") throw new ArgumentException("Unknown collection.");
                int offset=int.Parse(args["offset"]), size=int.Parse(args["count"]);
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                return JsonSerializer.Serialize(new { success=true,message="Entities read",values=new Dictionary<string,string>(),entities=entities.Skip(offset).Take(size).Select(entity=>new {entity.Id,entity.Name,values=new {x=entity.X.ToString(culture),y=entity.Y.ToString(culture),z=entity.Z.ToString(culture)} }),hasMore=entities.Count>offset+size },json);
            default: throw new ArgumentException("Unknown command.");
        }
        return JsonSerializer.Serialize(new {success=true,message="Game action completed",values=new {money=money.ToString(),entityCount=entities.Count.ToString(),thread=Environment.CurrentManagedThreadId.ToString(),x=entities[0].X.ToString(System.Globalization.CultureInfo.InvariantCulture),y=entities[0].Y.ToString(System.Globalization.CultureInfo.InvariantCulture),z=entities[0].Z.ToString(System.Globalization.CultureInfo.InvariantCulture)}},json);
    }
    private sealed record Entity(string Id,string Name,double X,double Y,double Z);
}
