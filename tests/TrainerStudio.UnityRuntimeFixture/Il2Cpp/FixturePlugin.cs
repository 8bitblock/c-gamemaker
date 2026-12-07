using BepInEx;
using BepInEx.Unity.IL2CPP;
using System.Threading;

namespace TrainerStudio.UnityRuntimeFixture;

[BepInPlugin("trainerstudio.owned.fixture", "Trainer Studio Owned Runtime Fixture", "1.0.0")]
[BepInDependency("trainerstudio.helper.runtime")]
public sealed class FixturePlugin : BasePlugin
{
    public override void Load()
    {
        FixtureState.LoadThread = Thread.CurrentThread.ManagedThreadId;
        Log.LogInfo("Owned fixture loaded; no host game state is modified.");
    }
}
