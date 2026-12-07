using System.Globalization;
using System.Text.Json;

namespace TrainerStudio.Core;

public sealed class PublishedTrainerStore
{
    private const int MaximumSnapshotBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions PublicationJson = new(JsonDefaults.Options) { WriteIndented = true };
    public static string? PublicationError(GameProfile profile)
    {
        try { Validate(new PublishedTrainerSnapshot { SchemaVersion = AuthoringValidation.RequiredSchema(profile), Profile = profile, PublishedAt = DateTimeOffset.UtcNow }, profile.Id); return null; }
        catch (InvalidDataException ex) { return ex.Message; }
    }
    private readonly SemaphoreSlim gate = new(1, 1);
    public string Root { get; }
    public string PublishedRoot => Path.Combine(Root, "published");
    public IReadOnlyList<string> Warnings { get; private set; } = [];
    public PublishedTrainerStore(string? root = null) => Root = Path.GetFullPath(root ?? TrainerDataPaths.Root);

    public async Task<PublishedTrainerSnapshot> PublishAsync(GameProfile profile)
    {
        // A publication is an immutable copy of the authoring model.
        var clone = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(profile, JsonDefaults.Options), JsonDefaults.Options)!;
        var snapshot = new PublishedTrainerSnapshot { SchemaVersion = AuthoringValidation.RequiredSchema(clone), Profile = clone, PublishedAt = DateTimeOffset.UtcNow };
        Validate(snapshot, profile.Id);
        await gate.WaitAsync();
        var createdAssetRoots = new List<string>();
        string? createdIcon = null;
        string? createdFiles = null;
        try
        {
            string directory = DirectoryFor(profile.Id);
            EnsureSafeDirectories(directory);
            Directory.CreateDirectory(directory);
            using var publicationLock = AcquirePublicationLock(directory);
            string path = Path.Combine(directory, "trainer.json");
            if (File.Exists(path)) await LoadCoreAsync(profile.Id); // Never replace a corrupt/newer document.
            if (clone.Files.Any(file => file.IncludeInNextBuild && !file.BuilderOnly))
            {
                createdFiles = Path.Combine(directory, "files", Guid.NewGuid().ToString("N"));
                clone.Files = await ProjectFileStore.CopySelectedAsync(clone, createdFiles);
            }
            else clone.Files = [];
            for (int i = 0; i < clone.Adapters.Count; i++)
            {
                string owned = Path.Combine(directory, "adapters", Guid.NewGuid().ToString("N"));
                createdAssetRoots.Add(owned);
                clone.Adapters[i] = await AdapterAssetStore.CopyAsync(clone.Adapters[i], owned);
            }
            if (!string.IsNullOrWhiteSpace(clone.IconPath))
            {
                if (!File.Exists(clone.IconPath)) throw new FileNotFoundException("The custom trainer icon no longer exists.", clone.IconPath);
                string extension = Path.GetExtension(clone.IconPath).ToLowerInvariant();
                if (extension is not (".png" or ".jpg" or ".jpeg" or ".ico" or ".bmp" or ".gif" or ".webp")) throw new InvalidDataException("Choose a PNG, JPEG, ICO, BMP, GIF, or WebP custom icon.");
                string destination = Path.Combine(directory, "icon-" + Guid.NewGuid().ToString("N") + extension);
                createdIcon = destination;
                File.Copy(clone.IconPath, destination, overwrite: false);
                clone.IconPath = destination;
            }
            foreach (var control in clone.Controls) control.Recipe.SessionId = null;
            string temporary = Path.Combine(directory, "trainer." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await JsonSerializer.SerializeAsync(stream, snapshot, PublicationJson);
                    if (stream.Length > MaximumSnapshotBytes)
                        throw new InvalidDataException("Published trainer exceeds the 8 MB limit. Reduce its control or script content before publishing.");
                }
                if (File.Exists(path)) File.Replace(temporary, path, path + ".bak");
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return snapshot;
        }
        catch
        {
            // Only remove new, uniquely named publication assets. The previous
            // trainer and its backup continue to reference their own versions.
            string parent = Path.GetFullPath(Path.Combine(DirectoryFor(profile.Id), "adapters"));
            foreach (string created in createdAssetRoots)
            {
                string owned = Path.GetFullPath(created);
                if (string.Equals(Path.GetDirectoryName(owned), parent, StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(Path.GetFileName(owned), "N", out _) && Directory.Exists(owned))
                {
                    try { Directory.Delete(owned, recursive: true); }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                }
            }
            if (createdIcon is not null)
            {
                try { File.Delete(createdIcon); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            if (createdFiles is not null && Directory.Exists(createdFiles))
            {
                try { Directory.Delete(createdFiles, recursive: true); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        finally { gate.Release(); }
    }
    public Task<PublishedTrainerSnapshot> LoadAsync(Guid id) => LoadCoreAsync(id);
    private async Task<PublishedTrainerSnapshot> LoadCoreAsync(Guid id)
    {
        string directory = DirectoryFor(id); EnsureSafeDirectories(directory);
        string path = Path.Combine(directory, "trainer.json");
        if (!File.Exists(path)) throw new FileNotFoundException("This trainer is not published. Publish it from Trainer Maker first.", path);
        EnsureNotReparsePoint(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumSnapshotBytes) throw new InvalidDataException("Published trainer exceeds the 8 MB limit; the original was preserved.");
        PublishedTrainerSnapshot snapshot;
        try { snapshot = await JsonSerializer.DeserializeAsync<PublishedTrainerSnapshot>(stream, JsonDefaults.Options) ?? throw new InvalidDataException("Published trainer is empty."); }
        catch (JsonException ex) { throw new InvalidDataException("Published trainer is damaged; its original file was preserved.", ex); }
        // Older publications may contain values that the original writer did not
        // validate. Keep them readable so Maker can replace them with a corrected
        // snapshot (and retain the prior bytes as backup); activation validates too.
        Validate(snapshot, id, validateControlValues: false);
        if (!string.IsNullOrEmpty(snapshot.Profile.IconPath))
        {
            string icon = Path.GetFullPath(snapshot.Profile.IconPath);
            if (!string.Equals(Path.GetDirectoryName(icon), directory, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Published icon points outside its trainer folder; the original was preserved.");
            EnsureNotReparsePoint(icon);
        }
        foreach (var adapter in snapshot.Profile.Adapters)
        {
            string root = Path.GetFullPath(adapter.AssetRoot);
            if (!root.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Published adapter assets point outside the trainer folder.");
            try { AdapterAssetStore.Verify(adapter); }
            catch (InvalidOperationException ex) { throw new InvalidDataException("Published adapter assets no longer match their saved build.", ex); }
        }
        foreach (var file in snapshot.Profile.Files)
        {
            string pathToFile = Path.GetFullPath(file.StoredPath);
            if (!pathToFile.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !file.IncludeInNextBuild || file.BuilderOnly)
                throw new InvalidDataException("Published project files must be selected runtime assets inside their trainer folder.");
            for (string? part = pathToFile; part is not null && part.Length > directory.Length; part = Path.GetDirectoryName(part)) EnsureNotReparsePoint(part);
            ProjectFileStore.Verify(file);
        }
        return snapshot;
    }
    public async Task<IReadOnlyList<PublishedTrainerSnapshot>> ListAsync()
    {
        EnsureSafeDirectories(PublishedRoot);
        if (!Directory.Exists(PublishedRoot)) { Warnings = []; return []; }
        var trainers = new List<PublishedTrainerSnapshot>(); var warnings = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(PublishedRoot))
        {
            string name = Path.GetFileName(directory);
            if (!Guid.TryParseExact(name, "D", out var id)) { warnings.Add($"Ignored an unrecognized publication folder: {name}. Its files were preserved."); continue; }
            if (!File.Exists(Path.Combine(directory, "trainer.json"))) continue;
            try { trainers.Add(await LoadCoreAsync(id)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { warnings.Add($"Trainer {name}: {ex.Message}"); }
        }
        Warnings = warnings;
        return trainers.OrderBy(x => x.Profile.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public async Task<OperationResult> UnpublishAsync(Guid id)
    {
        await gate.WaitAsync();
        try
        {
            string directory = DirectoryFor(id); EnsureSafeDirectories(directory);
            string path = Path.Combine(directory, "trainer.json");
            if (!File.Exists(path)) return new(true, "Trainer is already unpublished.");
            using var publicationLock = AcquirePublicationLock(directory);
            await LoadCoreAsync(id); // Refuse to move unknown-schema, corrupt, or unsafe documents.
            File.Move(path, Path.Combine(directory, "trainer.unpublished." + Guid.NewGuid().ToString("N") + ".json"));
            return new(true, "Trainer unpublished. Its saved snapshot and icons were preserved.");
        }
        finally { gate.Release(); }
    }
    private string DirectoryFor(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("A trainer ID is required.");
        return Path.Combine(PublishedRoot, id.ToString("D"));
    }
    private void EnsureSafeDirectories(string directory)
    {
        EnsureNotReparsePoint(Root); EnsureNotReparsePoint(PublishedRoot);
        if (!string.Equals(directory, PublishedRoot, StringComparison.OrdinalIgnoreCase)) EnsureNotReparsePoint(directory);
    }
    private static void EnsureNotReparsePoint(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("A publication path is a filesystem link; its files were preserved.");
    }
    private static FileStream AcquirePublicationLock(string directory)
    {
        string lockPath = Path.Combine(directory, "publication.lock"); EnsureNotReparsePoint(lockPath);
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("This trainer is being published by another window. Try again after it finishes.", ex); }
    }
    private static void Validate(PublishedTrainerSnapshot snapshot, Guid expectedId, bool validateControlValues = true)
    {
        if (snapshot.SchemaVersion is not (1 or 2 or 3) || snapshot.Profile is not { } p || p.Id == Guid.Empty || p.Id != expectedId || snapshot.PublishedAt == default) throw new InvalidDataException("Published trainer schema or identity is invalid; the original was preserved.");
        if (string.IsNullOrWhiteSpace(p.DisplayName) || string.IsNullOrWhiteSpace(p.ExecutablePath) ||
            !Path.IsPathFullyQualified(p.ExecutablePath) && !GameDiscoveryPaths.IsPortable(p) || p.Controls is null || p.Controls.Count == 0)
            throw new InvalidDataException("Publish a named trainer with an executable or portable game identity and at least one control.");
        if (p.ExpectedSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Accept and save the current game build in Trainer Maker before publishing.");
        if (p.Helpers is null || p.Helpers.Count > 64) throw new InvalidDataException("The published helper definitions are malformed.");
        var helperIds = new HashSet<Guid>();
        foreach (var helper in p.Helpers)
        {
            if (helper is null || helper.Id == Guid.Empty || !helperIds.Add(helper.Id) || string.IsNullOrWhiteSpace(helper.ClassName) ||
                helper.ClassName.Length > 64 || helper.Fields is null || helper.Fields.Count > 32)
                throw new InvalidDataException("A published helper has invalid identity, name, or values.");
            var fieldIds = new HashSet<Guid>();
            foreach (var field in helper.Fields)
            {
                if (field is null || !fieldIds.Add(field.Id)) throw new InvalidDataException("Published helper values need distinct identities.");
                try { TrainerCompatibility.ValidateField(field); }
                catch (ArgumentException ex) { throw new InvalidDataException("A published helper value is malformed.", ex); }
            }
        }
        if (p.AutomaticHelperId is { } automatic && !helperIds.Contains(automatic))
            throw new InvalidDataException("The published automatic helper identity is missing.");
        AuthoringValidation.Validate(p);
        var ids = new HashSet<Guid>();
        foreach (var c in p.Controls)
        {
            if (c is null || c.Id == Guid.Empty || !ids.Add(c.Id) || string.IsNullOrWhiteSpace(c.Name) || !Enum.IsDefined(c.Kind) || !Enum.IsDefined(c.ValueKind) || c.Recipe is null || !Enum.IsDefined(c.Recipe.Kind) || c.Recipe.PointerOffsets is null) throw new InvalidDataException("A trainer control has invalid identity or settings.");
            // A stale source hash merely removes automatic update eligibility;
            // well-formed edited scripts can still be published for an accepted build.
            try { TrainerCompatibility.ValidateManifest(c.UpdateCompatibility); }
            catch (ArgumentException ex) { throw new InvalidDataException($"'{c.Name}' has a malformed update compatibility manifest.", ex); }
            try { RuntimeRebindingCompatibility.Validate(c.RuntimeRebinding); }
            catch (ArgumentException ex) { throw new InvalidDataException($"'{c.Name}' has a malformed runtime rebinding manifest.", ex); }
            if (c.Kind is ControlKind.Script or ControlKind.ScriptToggle)
            {
                if (string.IsNullOrWhiteSpace(c.Script) || c.Script.Length > 1_000_000) throw new InvalidDataException($"Script '{c.Name}' is empty or too large.");
                if (c.Kind == ControlKind.ScriptToggle && (string.IsNullOrWhiteSpace(c.DisableScript) || c.DisableScript.Length > 1_000_000))
                    throw new InvalidDataException($"Script toggle '{c.Name}' needs an off script of at most 1,000,000 characters.");
                continue;
            }
            if (c.Recipe.Kind == AddressKind.Absolute) throw new InvalidDataException($"'{c.Name}' uses a session-only absolute address. Create a module, pointer, or pattern recipe before publishing.");
            if (string.IsNullOrWhiteSpace(c.Recipe.Module) || c.Recipe.Module.Length > 1024 || c.Recipe.Module.Any(char.IsControl)) throw new InvalidDataException($"'{c.Name}' needs a valid module for its persistent address recipe.");
            if (c.Recipe.PointerOffsets.Count > 32 || c.Recipe.Kind == AddressKind.PointerChain && c.Recipe.PointerOffsets.Count == 0 ||
                c.Recipe.Kind == AddressKind.PatternPointerChain && c.Recipe.PointerOffsets.Count == 0 && !c.Recipe.PatternRelative32)
                throw new InvalidDataException($"'{c.Name}' needs 1–32 pointer offsets, or a relative pattern address.");
            if (c.Recipe.PatternRelative32 && c.Recipe.Kind != AddressKind.PatternPointerChain)
                throw new InvalidDataException($"'{c.Name}' needs a pattern pointer recipe for a relative address.");
            if (c.Recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain)
            {
                if (c.Recipe.Pattern?.Length > 16_384) throw new InvalidDataException($"'{c.Name}' has an oversized byte pattern.");
                var bytes = (c.Recipe.Pattern ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (bytes.Length is < 1 or > 4096 || bytes.All(x => x is "?" or "??") || bytes.Any(x => x is not ("?" or "??") && (x.Length != 2 || !x.All(Uri.IsHexDigit)))) throw new InvalidDataException($"'{c.Name}' has an invalid byte pattern.");
            }
            if (c.IntervalMs is < 30 or > 60_000) throw new InvalidDataException($"'{c.Name}' has an invalid refresh interval.");
            if (c.Kind == ControlKind.Slider && (!double.IsFinite(c.Minimum) || !double.IsFinite(c.Maximum) || !double.IsFinite(c.Step) || c.Minimum > c.Maximum || c.Step <= 0)) throw new InvalidDataException($"'{c.Name}' has invalid slider bounds or step.");
            if (validateControlValues && c.Kind is ControlKind.Button or ControlKind.Toggle or ControlKind.Slider) ValidateControlValue(c);
        }
    }
    private static void ValidateControlValue(TrainerControl control)
    {
        double parsed;
        try
        {
            parsed = control.ValueKind switch
            {
                ValueKind.Int8 => sbyte.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.UInt8 => byte.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.Int16 => short.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.UInt16 => ushort.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.Int32 => int.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.UInt32 => uint.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.Int64 => long.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.UInt64 => ulong.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.Float32 => float.Parse(control.Value, CultureInfo.InvariantCulture),
                ValueKind.Float64 => double.Parse(control.Value, CultureInfo.InvariantCulture),
                _ => throw new ArgumentOutOfRangeException(nameof(control.ValueKind))
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        { throw new InvalidDataException($"'{control.Name}' has an invalid {control.ValueKind} value.", ex); }
        if (control.Kind != ControlKind.Slider) return;

        (double Minimum, double UpperExclusive)? integerRange = control.ValueKind switch
        {
            ValueKind.Int8 => (-128, 128), ValueKind.UInt8 => (0, 256),
            ValueKind.Int16 => (-32768, 32768), ValueKind.UInt16 => (0, 65536),
            ValueKind.Int32 => (-2147483648d, 2147483648d), ValueKind.UInt32 => (0, 4294967296d),
            ValueKind.Int64 => (-9223372036854775808d, 9223372036854775808d), ValueKind.UInt64 => (0, 18446744073709551616d),
            _ => null
        };
        if (integerRange is { } range)
        {
            if (control.Minimum != Math.Truncate(control.Minimum) || control.Maximum != Math.Truncate(control.Maximum) || control.Step != Math.Truncate(control.Step))
                throw new InvalidDataException($"'{control.Name}' needs whole-number slider bounds and step for {control.ValueKind}.");
            if (control.Minimum < range.Minimum || control.Maximum >= range.UpperExclusive)
                throw new InvalidDataException($"'{control.Name}' has slider bounds outside the {control.ValueKind} range.");
        }
        if (!double.TryParse(control.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double numeric) || !double.IsFinite(numeric)
            || !double.IsFinite(parsed) || numeric < control.Minimum || numeric > control.Maximum)
            throw new InvalidDataException($"'{control.Name}' needs a finite slider default within its bounds and value type.");
        if (!double.IsFinite(control.Maximum - control.Minimum)) throw new InvalidDataException($"'{control.Name}' has a slider range too large to represent.");
        double steps = (numeric - control.Minimum) / control.Step;
        if (!double.IsFinite(steps) || Math.Abs(steps - Math.Round(steps)) > Math.Max(1, Math.Abs(steps)) * 1e-9)
            throw new InvalidDataException($"'{control.Name}' has a slider default that does not match its step.");
    }
}

public static class TrainerDataPaths
{
    public static string Root => Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT") is { Length: > 0 } root ? Path.GetFullPath(root) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio");
}

