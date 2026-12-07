#load "require-identity.csx"
void RequireItemPlayer(GlacierEntitySnapshot player)
{
    RequireIdentity(player);
    if (!player.Interfaces.Contains("ZHitman5"))
        throw new InvalidOperationException("Load a mission with Agent 47 before searching for loose items.");
}
