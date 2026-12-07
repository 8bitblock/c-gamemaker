#load "require-identity.csx"
async System.Threading.Tasks.Task GrantToInventory(string name, string repositoryId)
{
    var player = game.Player.Inspect();
    RequireIdentity(player);
    if (!player.Properties.ContainsKey("trainer.InventoryGrant")) throw new InvalidOperationException("Inventory spawning requires the updated trainer and a playable mission.");
    var inventory = game.Entities.Get(player);
    string receipt = inventory.Set("trainer.InventoryGrant", repositoryId);
    string prefix = repositoryId + "|";
    if (!receipt.StartsWith(prefix, StringComparison.Ordinal) ||
        !uint.TryParse(receipt.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        throw new InvalidOperationException("The inventory request could not be confirmed. Check your inventory before trying again.");
    Log("Submitted " + name + " for 47's inventory.");
    string status = "Accepted; delivery unconfirmed";
    try
    {
        for (int check = 0; check <= 15; ++check)
        {
            if (check > 0) await Delay(200);
            var observation = inventory.Inspect().Properties;
            if (!observation.TryGetValue("trainer.InventoryGrant", out var lastReceipt) ||
                !receipt.Equals(lastReceipt.As<string>(), StringComparison.Ordinal) ||
                !observation.TryGetValue("trainer.InventoryGrantStatus", out var progress))
            {
                status = "Accepted; delivery unconfirmed";
                break;
            }
            status = progress.As<string>();
            if (status != "Queued") break;
        }
    }
    catch (Exception error) when (!Cancellation.IsCancellationRequested && error is InvalidOperationException or IOException)
    {
        status = "Accepted; delivery unconfirmed";
        Log("The inventory status could not be read: " + error.Message);
    }
    ReportState("hitman.inventory-grant", "Inventory request", name, status);
    Log(name + " - " + status + ".");
}
