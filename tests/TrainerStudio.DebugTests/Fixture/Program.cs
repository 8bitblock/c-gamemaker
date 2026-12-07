using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace DebugFixture;

internal static class Program
{
    private static void Main()
    {
        var player = new Player { Health = 123, Name = "Ada", Items = new int[123] };
        player.Items[0] = 7; player.Items[1] = 11; player.Items[2] = 13; player.Items[122] = 555;
        while (true) Tick(player);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static void Tick(Player player)
    {
        int marker = 424242;
        int health = player.Health;
        marker += health; // BREAKPOINT_TEST
        Touch(player);
        Thread.Sleep(50);
        GC.KeepAlive(marker);
        GC.KeepAlive(player);
        try { throw new InvalidOperationException("Expected debugger fixture exception"); }
        catch (InvalidOperationException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static void Touch(Player player)
    {
        GC.KeepAlive(player);
    }

    private class BasePlayer { public int Health = 80; }
    private struct Stats { public int Score; public int Lives; }
    private sealed class Player : BasePlayer
    {
        public new int Health;
        public string Name = "";
        public int[] Items = Array.Empty<int>();
        public Stats Details = new Stats { Score = 42, Lives = 3 };
    }
}
