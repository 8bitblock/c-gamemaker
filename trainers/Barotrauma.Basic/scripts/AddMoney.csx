#r "C:/Users/Oliver/AppData/Local/TrainerStudio/helpers/Barotrauma.Basic/Barotrauma.Basic.Helper.dll"
using Barotrauma.Basic;

// Change this positive amount, then compile, save and republish the control.
const int Amount = 10_000;
Cancellation.ThrowIfCancellationRequested();
var imageBase = Resolve(new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Barotrauma.exe", Offset = 0 });
var result = BasicTrainer.AddMoney(@"B:\SteamLibrary\steamapps\common\Barotrauma\Barotrauma.exe", imageBase, Amount, (address, value) => Write<int>(address, value));
Log(result);
var status = result.After;

ReportState("barotrauma.money", "Money", status.Money?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Unavailable", "Campaign bank");
ReportState("barotrauma.visibility", "Visibility", status.VisibilityMode switch { 0 => "See through walls", 1 => "Normal (Translucent)", 2 => "Opaque", _ => "Unavailable" }, "Current session");
