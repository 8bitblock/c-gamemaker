using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed class ProfileStore
{
    public string Root { get; }
    public string FilePath => Path.Combine(Root, "profiles.json");
    public string BackupPath => FilePath + ".bak";
    public bool HasBackup => File.Exists(BackupPath);
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? observedRevision;
    public ProfileStore(string? root = null) => Root = Path.GetFullPath(root ?? TrainerDataPaths.Root);
    public async Task<ProfileDocument> LoadAsync()
    {
        await gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Root);
            using var storageLock = await AcquireStorageLockAsync();
            byte[]? bytes = await ReadCurrentAsync();
            var document = bytes is null ? new ProfileDocument() : Deserialize(bytes);
            observedRevision = Revision(bytes);
            return document;
        }
        finally { gate.Release(); }
    }
    public Task SaveAsync(ProfileDocument document) => SaveCoreAsync(document, null);
    // Finalization must itself publish atomically. Keep the storage lock until both
    // writes succeed so a failed helper manifest cannot leave a newer starter saved.
    public Task SaveAndFinalizeAsync(ProfileDocument document, Func<Task> finalize) =>
        SaveCoreAsync(document, finalize ?? throw new ArgumentNullException(nameof(finalize)));
    private async Task SaveCoreAsync(ProfileDocument document, Func<Task>? finalize)
    {
        Validate(document);
        await gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Root);
            using var storageLock = await AcquireStorageLockAsync();
            byte[]? current = await ReadCurrentAsync();
            if (current is not null) Deserialize(current); // Never overwrite a damaged or newer library.
            if (Revision(current) != observedRevision) throw new ProfileStoreConflictException();
            var saved = document with { SchemaVersion = Math.Max(document.SchemaVersion, document.Profiles.Select(AuthoringValidation.RequiredSchema).DefaultIfEmpty(1).Max()) };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(saved, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true });
            if (current is not null && current.AsSpan().SequenceEqual(bytes))
            {
                if (finalize is not null) await finalize();
                return;
            }
            byte[]? previousBackup = finalize is not null && File.Exists(BackupPath) ? await File.ReadAllBytesAsync(BackupPath) : null;
            await ReplaceAsync(bytes, current is not null ? BackupPath : null);
            string? savedRevision = Revision(bytes);
            try
            {
                if (finalize is not null) await finalize();
            }
            catch (Exception failure)
            {
                try
                {
                    // Cooperating Makers are excluded by profiles.lock. Also refuse
                    // to replace a file modified directly while finalization ran.
                    if (Revision(await ReadCurrentAsync()) != savedRevision) throw new ProfileStoreConflictException();
                    if (current is null) File.Delete(FilePath); else await ReplaceAsync(current, null);
                    observedRevision = Revision(current);
                    if (previousBackup is null) File.Delete(BackupPath);
                    else await RestoreBackupBytesAsync(previousBackup);
                }
                catch (Exception rollbackFailure)
                {
                    throw new IOException("The helper could not be finalized, and the project library could not be restored completely. Reload the library before saving; the editor draft is preserved.", new AggregateException(failure, rollbackFailure));
                }
                throw;
            }
            observedRevision = savedRevision;
        }
        finally { gate.Release(); }
    }
    public async Task<ProfileBackupSnapshot> CaptureBackupAsync()
    {
        await gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Root);
            using var storageLock = await AcquireStorageLockAsync();
            return new ProfileBackupSnapshot(BackupPath, await ReadBackupAsync());
        }
        finally { gate.Release(); }
    }
    public async Task<ProfileDocument> RestoreBackupAsync(ProfileBackupSnapshot? snapshot = null)
    {
        await gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Root);
            using var storageLock = await AcquireStorageLockAsync();
            if (snapshot is not null && !string.Equals(snapshot.SourcePath, BackupPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected backup belongs to a different project library.");
            byte[] bytes = snapshot?.Bytes ?? await ReadBackupAsync();
            var document = Deserialize(bytes);
            // Recovery is explicit. Preserve even unreadable/current-schema-unknown data
            // separately, and retain the recovery backup for another recovery attempt.
            string? preserved = File.Exists(FilePath)
                ? Path.Combine(Root, "profiles.before-restore." + Guid.NewGuid().ToString("N") + ".json") : null;
            await ReplaceAsync(bytes, preserved);
            observedRevision = Revision(bytes);
            return document;
        }
        finally { gate.Release(); }
    }
    private async Task<byte[]> ReadBackupAsync()
    {
        if (!File.Exists(BackupPath)) throw new FileNotFoundException("No saved project backup is available.", BackupPath);
        byte[] bytes = await File.ReadAllBytesAsync(BackupPath);
        Deserialize(bytes);
        return bytes;
    }
    private async Task<byte[]?> ReadCurrentAsync() => File.Exists(FilePath) ? await File.ReadAllBytesAsync(FilePath) : null;
    private static string? Revision(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
    private static ProfileDocument Deserialize(byte[] bytes)
    {
        ProfileDocument document;
        try { document = JsonSerializer.Deserialize<ProfileDocument>(bytes, JsonDefaults.Options) ?? throw new InvalidDataException("Profile library is empty or damaged. Your original file has been preserved."); }
        catch (JsonException ex) { throw new InvalidDataException("Profile library is damaged. Your original file has been preserved.", ex); }
        if (document.SchemaVersion is not (1 or 2 or 3)) throw new InvalidDataException($"This library uses schema {document.SchemaVersion}. This version supports schemas 1, 2 and 3; the original file has been preserved.");
        Validate(document);
        return document;
    }
    private async Task ReplaceAsync(byte[] bytes, string? backupPath)
    {
        string temporary = Path.Combine(Root, "profiles." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes);
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, backupPath);
            else File.Move(temporary, FilePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private async Task RestoreBackupBytesAsync(byte[] bytes)
    {
        string temporary = Path.Combine(Root, "profiles.backup." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes);
            File.Move(temporary, BackupPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private async Task<FileStream> AcquireStorageLockAsync()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(Root, "profiles.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && started.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(40); }
        }
    }
    public static void Validate(ProfileDocument document)
    {
        if (document.SchemaVersion is not (1 or 2 or 3) || document.Profiles is null) throw new InvalidDataException("Invalid profile library structure. The original file has been preserved.");
        var ids = new HashSet<Guid>();
        foreach (var profile in document.Profiles)
        {
            if (profile is null || profile.Id == Guid.Empty || !ids.Add(profile.Id) || string.IsNullOrWhiteSpace(profile.DisplayName) || string.IsNullOrWhiteSpace(profile.ExecutablePath) || !Path.IsPathFullyQualified(profile.ExecutablePath) || profile.Controls is null || !Enum.IsDefined(profile.Backend))
                throw new InvalidDataException("A saved profile contains invalid identity, name, path, or controls. The original file has been preserved.");
            var controls = new HashSet<Guid>();
            foreach (var control in profile.Controls)
            {
                if (control is null || control.Id == Guid.Empty || !controls.Add(control.Id) || string.IsNullOrWhiteSpace(control.Name) || control.Recipe is null || control.Recipe.PointerOffsets is null || !Enum.IsDefined(control.Kind) || !Enum.IsDefined(control.ValueKind) || !Enum.IsDefined(control.Recipe.Kind))
                    throw new InvalidDataException("A saved trainer control is malformed. The original file has been preserved.");
                if (control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) ValidateRecipe(control.Recipe);
                if (control.Script is null || control.DisableScript is null || control.Script.Length > 1_000_000 || control.DisableScript.Length > 1_000_000)
                    throw new InvalidDataException("A saved script exceeds its limits or is missing source text.");
                // Editing generated source makes its manifest stale, not a corrupt
                // draft. Eligibility compares the hashes only when activating it.
                try { TrainerCompatibility.ValidateManifest(control.UpdateCompatibility); RuntimeRebindingCompatibility.Validate(control.RuntimeRebinding); }
                catch (ArgumentException ex) { throw new InvalidDataException("A saved update compatibility manifest is malformed.", ex); }
            }
            if (profile.Helpers is null || profile.Helpers.Count > 64 || profile.PointerCandidates is null || profile.PointerCandidates.Count > 100)
                throw new InvalidDataException("Saved helper definitions or pointer candidates are malformed. The original file has been preserved.");
            AuthoringValidation.Validate(profile);
            var helpers = new HashSet<Guid>();
            foreach (var helper in profile.Helpers)
            {
                if (helper is null || helper.Id == Guid.Empty || !helpers.Add(helper.Id)) throw new InvalidDataException("A saved helper has an invalid identity.");
                // This storage reader is also shared by Launcher, which does not
                // ship Maker's compiler. Generation performs the semantic checks.
                if (string.IsNullOrWhiteSpace(helper.ClassName) || helper.ClassName.Length > 64 || helper.Fields is null || helper.Fields.Count > 32)
                    throw new InvalidDataException("A saved helper has invalid names or values.");
                var fieldIds = new HashSet<Guid>();
                foreach (var field in helper.Fields)
                {
                    if (field is null || !fieldIds.Add(field.Id)) throw new InvalidDataException("A saved helper value has an invalid identity.");
                    try { TrainerCompatibility.ValidateField(field); }
                    catch (ArgumentException ex) { throw new InvalidDataException("A saved helper value is malformed.", ex); }
                }
            }
            if (profile.AutomaticHelperId is { } automaticId && !helpers.Contains(automaticId))
                throw new InvalidDataException("The automatic helper identity does not refer to a saved helper.");
            foreach (var recipe in profile.PointerCandidates)
            {
                if (recipe is null || recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 4 ||
                    recipe.Kind is not (AddressKind.ModuleOffset or AddressKind.PointerChain) || string.IsNullOrWhiteSpace(recipe.Module))
                    throw new InvalidDataException("A saved pointer candidate is malformed.");
                ValidateRecipe(recipe);
            }
        }
    }

    private static void ValidateRecipe(AddressRecipe recipe)
    {
        if (recipe.PointerOffsets.Count > 32 || recipe.Module is null || recipe.Module.Length > 1024 || recipe.Module.Any(char.IsControl) ||
            recipe.Pattern?.Length > 16_384 || recipe.Kind != AddressKind.Absolute && string.IsNullOrWhiteSpace(recipe.Module))
            throw new InvalidDataException("A saved address recipe has invalid module, pattern, or pointer limits.");
        if (recipe.Kind == AddressKind.PointerChain && recipe.PointerOffsets.Count == 0 ||
            recipe.Kind == AddressKind.PatternPointerChain && recipe.PointerOffsets.Count == 0 && !recipe.PatternRelative32 ||
            recipe.PatternRelative32 && recipe.Kind != AddressKind.PatternPointerChain)
            throw new InvalidDataException("A saved pointer recipe needs offsets or a supported relative address.");
        if (recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain)
        {
            var bytes = (recipe.Pattern ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (bytes.Length is < 1 or > 4096 || bytes.All(value => value is "?" or "??") ||
                bytes.Any(value => value is not ("?" or "??") && (value.Length != 2 || !value.All(Uri.IsHexDigit))))
                throw new InvalidDataException("A saved address recipe has an invalid byte pattern.");
        }
    }
    public string CopyIcon(string source, Guid profileId)
    {
        string dir = Path.Combine(Root, "icons");
        Directory.CreateDirectory(dir);
        string fullSource = Path.GetFullPath(source);
        string name = Path.GetFileName(fullSource);
        if (string.Equals(Path.GetDirectoryName(fullSource), dir, StringComparison.OrdinalIgnoreCase)
            && (name.Equals(profileId + Path.GetExtension(name), StringComparison.OrdinalIgnoreCase) || name.StartsWith(profileId + "-", StringComparison.OrdinalIgnoreCase)))
            return fullSource;
        // Saved libraries and backups keep their icon content even if a later
        // profile edit fails or another window changed the library first.
        string target = Path.Combine(dir, profileId + "-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source).ToLowerInvariant());
        File.Copy(fullSource, target, overwrite: false);
        return target;
    }
}

public sealed class ProfileStoreConflictException() : IOException("The project library changed in another window or process. Reload the project library before saving; your saved files and backup were preserved.");

public sealed class ProfileBackupSnapshot
{
    internal string SourcePath { get; }
    internal byte[] Bytes { get; }
    internal ProfileBackupSnapshot(string sourcePath, byte[] bytes) { SourcePath = sourcePath; Bytes = bytes; }
}
