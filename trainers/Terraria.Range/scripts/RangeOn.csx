#r "trainer-helper:7f43d477f77e7b54b8cd566483e86d89b084848af401c0356424321c3e2c34eb"
// TrainerStudio.Terraria.Range v1
Cancellation.ThrowIfCancellationRequested();

var range = new TerrariaPlayerRange(Api);
range.ExtraTiles = 15;
Log($"Extra player reach: {range.ExtraTiles} tiles");
ReportState("terraria.playerRange", "Extra player reach", range.ExtraTiles.ToString());