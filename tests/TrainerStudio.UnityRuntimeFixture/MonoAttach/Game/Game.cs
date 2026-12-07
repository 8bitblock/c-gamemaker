using System.Threading;

namespace Fixture;

/// <summary>Owned game state for the attached Mono runtime test; the host calls Update once per frame on its window thread.</summary>
public static class Game
{
    public static int Score = 7;
    public static int Updates;
    public static string Greeting = "hello";
    public static readonly Server Session = new();
    private static int mainThread;

    public static void Initialize() => mainThread = Thread.CurrentThread.ManagedThreadId;
    public static void Update() => Updates++;
    public static bool OnMainThread() => Thread.CurrentThread.ManagedThreadId == mainThread;
    public static int Add(int left, int right) => left + right;
}

public sealed class Server
{
    public readonly Account Current = new();
}

public sealed class Account
{
    public int Revision;
    public void send_account_update(int revision)
    {
        if (!Game.OnMainThread()) throw new System.InvalidOperationException("The account update must run on the fixture's game thread.");
        Revision = revision;
    }
    public void send_account_update(string value) => throw new System.InvalidOperationException("The wrong overload was invoked.");
}
