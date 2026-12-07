#r "C:/Users/Oliver/AppData/Local/TrainerStudio/helpers/Barotrauma.Basic/Barotrauma.Basic.Helper.dll"
using Barotrauma.Basic;

Cancellation.ThrowIfCancellationRequested();
var imageBase = Resolve(new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Barotrauma.exe", Offset = 0 });
var status = BasicTrainer.InspectWorld(@"B:\SteamLibrary\steamapps\common\Barotrauma\Barotrauma.exe", imageBase);
Log(status);

ReportState("barotrauma.money", "Money", status.Money?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Unavailable", "Campaign bank");
ReportState("barotrauma.visibility", "Visibility", status.VisibilityMode switch { 0 => "See through walls", 1 => "Normal (Translucent)", 2 => "Opaque", _ => "Unavailable" }, "Current session");
