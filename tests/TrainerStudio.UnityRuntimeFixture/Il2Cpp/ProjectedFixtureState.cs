using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace TrainerStudio.UnityRuntimeFixture;

// Owned native-backed collections exercise IL2CPP projections without touching game data.
public static class ProjectedFixtureState
{
    public static Il2CppStructArray<int> Numbers = new Il2CppStructArray<int>(new[] { 10, 20, 30 });
    public static Il2CppSystem.Collections.Generic.List<int> NumberList = CreateList();
    private static Il2CppSystem.Collections.Generic.List<int> CreateList()
    {
        var values = new Il2CppSystem.Collections.Generic.List<int>();
        values.Add(40); values.Add(50); return values;
    }
}
