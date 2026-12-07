using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace TrainerStudio.UnityRuntimeFixture;

// Original fixture data only. It never reads or modifies the host game's state.
public enum FixtureMode : short { Normal = 0, Hard = 3 }
public sealed class FixturePlayer
{
    public int Id;
    public string Key = "";
    public int Score;
    public readonly int ReadonlyValue = 72;
    public int Add(int amount) { FixtureState.LastCallThread = Thread.CurrentThread.ManagedThreadId; FixtureState.Calls++; return Score += amount; }
    public float Add(float amount) { FixtureState.LastCallThread = Thread.CurrentThread.ManagedThreadId; FixtureState.Calls++; return Score + amount; }
}
public static class FixtureState
{
    public static int LoadThread;
    public static int UpdateThread;
    public static int LastCallThread;
    public static int Calls;
    public static int Current;
    public static bool Enabled = true;
    public static string Label = "fixture";
    public static FixtureMode Mode = FixtureMode.Hard;
    public static int[] Numbers = { 10, 20, 30 };
    public static List<int> NumberList = new List<int> { 40, 50 };
    public static FixturePlayer[] Players = { new FixturePlayer { Id = 1, Key = "first", Score = 100 }, new FixturePlayer { Id = 2, Key = "second", Score = 200 } };
    public static List<FixturePlayer> PlayerList = new List<FixturePlayer>(Players);
    public static Vector2 Position2 = new Vector2(1, 2);
    public static Vector3 Position3 = new Vector3(3, 4, 5);
    public static Quaternion Rotation = new Quaternion(0, 0, 0, 1);
    public static FixturePlayer Echo(FixturePlayer player) { LastCallThread = Thread.CurrentThread.ManagedThreadId; Calls++; return player; }
    public static string Echo(string value) { LastCallThread = Thread.CurrentThread.ManagedThreadId; Calls++; return value; }
    public static Vector2 Echo(Vector2 value) { LastCallThread = Thread.CurrentThread.ManagedThreadId; Calls++; return value; }
    public static Vector3 Echo(Vector3 value) { LastCallThread = Thread.CurrentThread.ManagedThreadId; Calls++; return value; }
    public static Quaternion Echo(Quaternion value) { LastCallThread = Thread.CurrentThread.ManagedThreadId; Calls++; return value; }
}
