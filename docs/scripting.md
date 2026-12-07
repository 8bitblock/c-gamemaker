# Writing trainer scripts

Open **Trainer workshop**, select **Create helper DLL**, and keep the generated reference, imports and `game` setup. Type `game.` to explore the helper; **Helper inspector** searches the available methods and fields. Compile checks the script without running it.

## Inputs in one line

The toolbar inserts these declarations and automatically creates matching controls. Edit the literal settings in the script, then use the returned variables in your logic:

```csharp
var name = Inputs.Text("name", "Player", label: "Character name");
var amount = Inputs.Number("amount", 100, label: "Amount");
var speed = Inputs.Slider("speed", 1.0, 0.0, 3.0, 0.5, label: "Speed");
var enabled = Inputs.Toggle("enabled", true, label: "Enable feature");
var mode = Inputs.Choice("mode", "Normal", new[] { "Normal", "Fast" }, label: "Mode");
Log($"{name}: {amount}, speed {speed}, enabled {enabled}, mode {mode}");
```

`Inputs.Toggle` creates a checkbox. It returns `bool`; it does not repeatedly run a script or create an On/Off action. Choose **Toggle** as the control type for separate On and Off scripts. Repeated input keys on both sides must have identical settings. Changing a checkbox or slider does not execute the script; **Run** uses the prepared values and hotkeys use saved defaults.

Settings must be literals so Maker can build the input controls without executing code. Integer and decimal literals infer the numeric type; use `Inputs.Number<float>("speed", 1.0f)` when a game API needs `float`.

## Dropdown choices

Use **+ Dropdown** or type `Inputs.Choice` to select from fixed values. The returned variable has the same type as the choices. Optional display labels let a friendly name represent an exact game value:

```csharp
var mode = Inputs.Choice("mode", "Normal", new[] { "Normal", "Fast" });
var team = Inputs.Choice("team", 0, new[] { 0, 1, 2 }, new[] { "None", "Blue", "Red" }, label: "Team");
var scale = Inputs.Choice("scale", 1.0f, new[] { 0.5f, 1.0f, 2.0f }, label: "Scale");
Log($"{mode}: team {team}, scale {scale}");
```

Enums declared directly in the script and enums from `System` also work. Their member names become the display labels unless you supply labels:

```csharp
enum Mode { Normal = 0, Fast = 4 }
var mode = Inputs.Choice("mode", Mode.Normal, new[] { Mode.Normal, Mode.Fast });
Log(mode);
```

Input discovery reads declarations without running code or loading helper DLLs. For an enum supplied by a game helper, declare numeric choices with labels and cast the selected number to the helper's enum where you use it. Keep the numeric values consistent with that helper.

Supply between 1 and 256 distinct choices, and put the default in the list. A labels array must contain one nonempty label per choice. Text values preserve case, spaces and leading zeroes: `"01"` and `"1"` remain different choices. Integer values, including `long` and `ulong`, retain their exact values when saved or shared. Options must be literal arrays or collection expressions; building the list from game state is not supported.

The same declarations create dropdowns in both Maker editors and the shared trainer. Save, Run, On/Off scripts and portable builds use the same validated settings. The action composer can also use text choices through **Use text choice values**. Changing a selection only prepares a value; run the action to apply it.

## Repeat an action

```csharp
await Repeat(5, 250, () =>
{
    Log("Put one action here.");
});
```

This runs five times: the first call starts immediately, then waits 250 milliseconds between calls. There is no wait after the last call. Calls run sequentially and the first error ends the sequence. Use repetitions only for actions that you intend to perform repeatedly; an uncertain write failure is never automatically retried.

An asynchronous callback is awaited before the next call:

```csharp
await Repeat(3, 100, async () =>
{
    Log("Starting an action");
    await Delay(50);
    Log("Action finished");
});
```

Use **Run** for a finite repeated script and adjust its deadline to cover the total duration. **Stop**, detach and the script deadline cancel the delays. Callback code should use `Delay` or `Cancellation` for its own waits. Counts support 0–1,000,000; intervals support 1–60,000 milliseconds.

## Wait for the game to be ready

After the generated `game` setup, a helper with `game.Player` can use:

```csharp
if (!await WaitUntil(() => game.Player.Exists(), timeoutMilliseconds: 10000))
{
    Log("Enter a match, then run this control again.");
    return;
}

// Your player action goes here.
```

`WaitUntil` checks immediately and then every 100 milliseconds. It returns `false` when the timeout expires and propagates errors and cancellation. The timeout defaults to ten seconds and can be 1 millisecond to one hour. Set `pollMilliseconds` to change the interval. Conditions should be quick read-only checks; keep writes after the successful wait. A running callback cannot be interrupted by the poll timeout, so avoid blocking operations inside it.

The exact readiness expression depends on the generated helper. These convenience methods organize your logic; the helper still supplies game-specific fields and methods. If you prefer to keep local scripting logic outside a control, add a project `.csx` file and reference it with `#load "actions.csx"`; include it in the portable build.

## Sharing the script

Keep the generated `trainer-helper:` reference. Use `AssetPath("data/settings.json")` for included project files and module names or saved recipes for game addresses. A script should resolve an address for its current attachment rather than preserve an address from an earlier process. Eligible Mono/IL2CPP helper calls inside `Repeat` and `WaitUntil` callbacks participate in runtime rebinding just like direct calls.

## Additions and fixes

- Added one-line checkbox declarations in both Maker editors, with Boolean validation and saved run values.
- Added sequential `Repeat` and read-only `WaitUntil` helpers with cancellation, timeout handling and completion guidance.
- Preserved runtime dependency analysis for helper calls inside these callbacks and kept unsupported raw access under the existing build checks.
- Added one-line dropdown declarations for exact text, numeric and enum values, optional labels, autocomplete and insertion buttons in both Maker editors.
- Preserved dropdown options and selected value types through save, execution, publication and portable builds; fixed conflicting On/Off choice declarations being accepted.
- Added text choices to the action composer and kept numeric-looking text values distinct in the shared trainer.
