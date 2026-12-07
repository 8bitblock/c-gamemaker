using System.Globalization;
using TrainerStudio.Core;

/// <summary>Controls extra local-player reach in the Terraria Range game copy.</summary>
public sealed class TerrariaPlayerRange
{
    private readonly ITrainerScriptApi api;

    /// <summary>Connects to the current script's checked game API.</summary>
    public TerrariaPlayerRange(ITrainerScriptApi api) => this.api = api ?? throw new ArgumentNullException(nameof(api));

    /// <summary>
    /// Extra horizontal and vertical tiles, from 0 to 100. Set 0 to use the game's normal reach.
    /// The game applies this setting during its range checks; the script does not need to keep running.
    /// Requires the isolated game copy prepared by Terraria Range setup.
    /// </summary>
    public int ExtraTiles
    {
        get
        {
            api.Cancellation.ThrowIfCancellationRequested();
            var result = api.Managed(new(Recipe(), Minimum: "0", Maximum: "100"));
            return int.Parse(result.Value, CultureInfo.InvariantCulture);
        }
        set => Set(value);
    }

    /// <summary>Applies one checked setting change. Zero disables the extra reach.</summary>
    public void Set(int extraTiles)
    {
        if (extraTiles is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(extraTiles), "Choose between 0 and 100 extra tiles.");
        api.Cancellation.ThrowIfCancellationRequested();
        api.Managed(new(Recipe(), ManagedFieldOperation.Set, extraTiles.ToString(CultureInfo.InvariantCulture), Minimum: "0", Maximum: "100"));
    }

    private static ManagedFieldRecipe Recipe() => new()
    {
        Module = "Terraria.exe",
        TypeName = "TrainerStudio.TerrariaRange",
        StaticField = "ExtraTiles",
        StaticFieldType = "System.Int32",
        ValueKind = ValueKind.Int32
    };
}
