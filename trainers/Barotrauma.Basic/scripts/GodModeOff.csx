#r "C:/Users/Oliver/AppData/Local/TrainerStudio/helpers/Barotrauma.Basic/Barotrauma.Basic.Helper.dll"
using Barotrauma.Basic;

Cancellation.ThrowIfCancellationRequested();
var imageBase = Resolve(new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Barotrauma.exe", Offset = 0 });
var result = BasicTrainer.SetGodMode(@"B:\SteamLibrary\steamapps\common\Barotrauma\Barotrauma.exe", imageBase, false, (address, value) => Write<byte>(address, value));
Log(result);
var status = result.After;

ReportState("barotrauma.godmode", "God mode", status.GodMode ? "ON" : "OFF", status.CharacterName);
ReportState("barotrauma.oxygen", "Oxygen", $"{status.OxygenPercentage:0.##}%", status.CharacterName);
