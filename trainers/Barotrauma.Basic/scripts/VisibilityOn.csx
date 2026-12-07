#r "C:/Users/Oliver/AppData/Local/TrainerStudio/helpers/Barotrauma.Basic/Barotrauma.Basic.Helper.dll"
using Barotrauma.Basic;

// None removes line-of-sight occlusion. Lighting and blindness stay unchanged.
Cancellation.ThrowIfCancellationRequested();
var imageBase = Resolve(new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Barotrauma.exe", Offset = 0 });
var result = BasicTrainer.SetVisibility(@"B:\SteamLibrary\steamapps\common\Barotrauma\Barotrauma.exe", imageBase, 0, (address, value) => Write<int>(address, value));
Log(result);
var status = result.After;

ReportState("barotrauma.money", "Money", status.Money?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Unavailable", "Campaign bank");
ReportState("barotrauma.visibility", "Visibility", status.VisibilityMode switch { 0 => "See through walls", 1 => "Normal (Translucent)", 2 => "Opaque", _ => "Unavailable" }, "Current session");
