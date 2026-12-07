using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record PublicationReadinessRow(Guid ControlId, string Name, string Change, string Readiness, string Validation = "Not checked against a process");
public sealed record PublicationReadinessReport(string BuildStatus, string Changes, bool CanPublish, IReadOnlyList<PublicationReadinessRow> Controls, string? Blocker = null);

public static class PublicationReadiness
{
    public static PublicationReadinessReport Assess(GameProfile saved, PublishedTrainerSnapshot? published, string? currentFingerprint)
    {
        bool buildMatches = currentFingerprint is not null && string.Equals(saved.ExpectedSha256, currentFingerprint, StringComparison.OrdinalIgnoreCase);
        string build = currentFingerprint is null ? "Target executable unavailable" : buildMatches ? "Accepted build matches the current executable" : "Current build is not accepted. Validate recipes, then accept this build.";
        var previous = published?.Profile.Controls.ToDictionary(c => c.Id) ?? [];
        var rows = saved.Controls.Select(c => new PublicationReadinessRow(c.Id, c.Name,
            !previous.TryGetValue(c.Id, out var old) ? "Added" : ControlSignature(c) == ControlSignature(old) ? "Unchanged" : "Changed",
            // Build acceptance is reported separately, so an imported project's
            // missing fingerprint does not hide its actual recipe problems.
            PublishedTrainerStore.PublicationError(saved with { Controls = [c], ExpectedSha256 = new string('0', 64) }) ??
            (TrainerCompatibility.CanRevalidate(c) ? "Publishable · field checks after updates" : "Publishable · accepted build required"))).ToList();
        foreach (var removed in previous.Values.Where(c => saved.Controls.All(current => current.Id != c.Id)))
            rows.Add(new(removed.Id, removed.Name, "Removed", "Will be removed on publication", "Not applicable"));
        string changes = published is null ? "No published snapshot yet" : ProfileSignature(saved) == ProfileSignature(published.Profile) ? "Project settings unchanged" : "Project settings or icon changed";
        int count = rows.Count(r => r.Change != "Unchanged");
        changes += $" · {count} control change(s)";
        string? blocker = !buildMatches ? build : PublishedTrainerStore.PublicationError(saved) ?? IconError(saved.IconPath) ?? AdapterError(saved) ?? ProjectFilesError(saved);
        return new(build, changes, blocker is null, rows, blocker);
    }
    private static string? ProjectFilesError(GameProfile profile)
    {
        try { return TrainerStudio.Scripting.ScriptAssetResolvers.ValidateDependencies(profile).FirstOrDefault(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return "Project files are not ready: " + ex.Message; }
    }
    private static string? AdapterError(GameProfile profile)
    {
        try { foreach (var adapter in profile.Adapters) AdapterAssetStore.Verify(adapter); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return "Adapter is not ready: " + ex.Message; }
    }
    private static string? IconError(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!File.Exists(path)) return "The custom trainer icon no longer exists. Choose an available icon before publishing.";
        if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".ico" or ".bmp" or ".gif" or ".webp"))
            return "Choose a PNG, JPEG, ICO, BMP, GIF, or WebP custom icon before publishing.";
        try { using var stream = File.OpenRead(path); return null; }
        catch (IOException) { return "The custom trainer icon cannot be read. Close any application locking it before publishing."; }
        catch (UnauthorizedAccessException) { return "The custom trainer icon cannot be read with this application's permissions."; }
    }
    private static string ControlSignature(TrainerControl control) => JsonSerializer.Serialize(control with { Recipe = control.Recipe with { SessionId = null } }, JsonDefaults.Options);
    private static string ProfileSignature(GameProfile profile)
    {
        string icon = "";
        if (!string.IsNullOrWhiteSpace(profile.IconPath))
        {
            try { using var stream = File.OpenRead(profile.IconPath); icon = Convert.ToHexString(SHA256.HashData(stream)); }
            catch (IOException) { icon = "missing:" + profile.IconPath; }
            catch (UnauthorizedAccessException) { icon = "unavailable:" + profile.IconPath; }
        }
        return JsonSerializer.Serialize(new { Profile = profile with { Controls = [], IconPath = icon, Archived = false,
            Adapters = profile.Adapters.Select(a => a with { AssetRoot = "" }).ToList(),
            Files = profile.Files.Where(file => file.IncludeInNextBuild && !file.BuilderOnly).Select(file => file with { StoredPath = "", ReferenceAliases = [] }).ToList() },
            Order = profile.Controls.Select(c => c.Id) }, JsonDefaults.Options);
    }
}
