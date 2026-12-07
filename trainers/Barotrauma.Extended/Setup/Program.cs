using System.Security.Cryptography;
using System.Text.Json;
using Barotrauma.Extended;
using Barotrauma.Extended.Setup;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

try { await SetupRunner.RunAsync(SetupOptions.Parse(args)); }
catch (Exception ex) { Console.Error.WriteLine(ex.GetBaseException().Message); Environment.ExitCode = 1; }

internal static class SetupRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonDefaults.Options) { WriteIndented = true };

    internal static async Task RunAsync(SetupOptions options)
    {
        foreach (string file in new[] { options.Game, options.Worker, Path.Combine(options.Helper, "Barotrauma.Extended.Client.dll"),
            Path.Combine(options.Helper, "Barotrauma.Extended.Bridge.dll"), Path.Combine(options.Helper, "Barotrauma.Extended.Tools.exe") })
            if (!File.Exists(file)) throw new FileNotFoundException("A required game, worker, or deployed helper file is missing.", file);
        string gameAssembly = Path.Combine(Path.GetDirectoryName(options.Game)!, "Barotrauma.dll");
        string gameAssemblySha256 = GameCompatibility.VerifyAssembly(gameAssembly);
        if (Directory.Exists(options.Output) && Directory.EnumerateFileSystemEntries(options.Output).Any())
            throw new IOException("Choose a new or empty output directory so prior previews and backups remain intact.");
        Directory.CreateDirectory(options.Output);
        var store = new ProfileStore(options.Root);
        var publishedStore = new PublishedTrainerStore(store.Root);
        var document = await store.LoadAsync();
        Guid trainerId = ControlGenerator.ProfileId(options.Separate);
        string publicationPath = Path.Combine(publishedStore.PublishedRoot, trainerId.ToString("D"), "trainer.json");
        byte[]? publicationBefore = await ReadOptionalAsync(publicationPath);
        GameProfile? published = publicationBefore is null ? null : (await publishedStore.LoadAsync(trainerId)).Profile;
        EnsureRevision(publicationBefore, await ReadOptionalAsync(publicationPath), "The published trainer changed while loading.");
        var authored = document.Profiles.SingleOrDefault(profile => profile.Id == trainerId);
        GameProfile source = authored ?? published ?? new() { Id = trainerId, ExecutablePath = options.Game };
        if (!Path.GetFullPath(source.ExecutablePath).Equals(options.Game, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The existing trainer ID belongs to a different executable. Its data was preserved.");
        string fingerprint = await BuildFingerprint.ComputeAsync(options.Game);
        string helperPath = Path.Combine(options.Helper, "Barotrauma.Extended.Client.dll");
        string helperHash = Hash(await File.ReadAllBytesAsync(helperPath))!;
        var generated = ControlGenerator.Build(source, options.Game, options.Helper, fingerprint, options.Separate);
        string? invalid = PublishedTrainerStore.PublicationError(generated.Profile);
        if (invalid is not null) throw new InvalidDataException(invalid);
        await WriteAsync(Path.Combine(options.Output, "profilepreview.json"), generated.Profile);
        await WriteAsync(Path.Combine(options.Output, "replaced-controls.json"), generated.Replaced);
        foreach (var spec in ControlGenerator.Specs)
        {
            var control = generated.Profile.Controls.Single(control => control.Id == ControlGenerator.ControlId(spec.Key, options.Separate));
            await File.WriteAllTextAsync(Path.Combine(options.Output, "canonical-" + spec.Key + ".csx"), control.Script);
            if (control.Kind == ControlKind.ScriptToggle)
                await File.WriteAllTextAsync(Path.Combine(options.Output, "canonical-" + spec.Key + ".off.csx"), control.DisableScript);
        }
        var compilation = new List<object>();
        bool allCompiled = true;
        await using (var worker = new RpcClient(options.Worker, killEntireProcessTree: true))
        {
            var before = await worker.InvokeAsync<MemoryStatus>("memory.status").WaitAsync(TimeSpan.FromSeconds(15));
            if (before.Attached) throw new InvalidOperationException("Compile worker unexpectedly attached to a target.");
            foreach (var control in generated.Profile.Controls.Where(control => control.Kind is ControlKind.Script or ControlKind.ScriptToggle))
            {
                foreach (var part in control.Kind == ControlKind.ScriptToggle ?
                    new[] { (Side: "on", Code: control.Script), (Side: "off", Code: control.DisableScript) } :
                    new[] { (Side: "action", Code: control.Script) })
                {
                    var result = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(part.Code)).WaitAsync(TimeSpan.FromSeconds(45));
                    compilation.Add(new { control.Id, control.Name, part.Side, SourceSha256 = Hash(System.Text.Encoding.UTF8.GetBytes(part.Code)), result.Success, result.Diagnostics });
                    allCompiled &= result.Success;
                    Console.WriteLine($"{(result.Success ? "PASS" : "FAIL")} {control.Name} ({part.Side})");
                }
            }
            var after = await worker.InvokeAsync<MemoryStatus>("memory.status").WaitAsync(TimeSpan.FromSeconds(15));
            if (after.Attached) throw new InvalidOperationException("Compile worker unexpectedly attached to a target.");
        }
        await WriteAsync(Path.Combine(options.Output, "compilation.json"), compilation);
        if (!allCompiled) throw new InvalidOperationException("One or more scripts failed compilation. No profile or publication was changed; review compilation.json.");
        if (fingerprint != await BuildFingerprint.ComputeAsync(options.Game) || gameAssemblySha256 != GameCompatibility.VerifyAssembly(gameAssembly) ||
            helperHash != Hash(await File.ReadAllBytesAsync(helperPath)))
            throw new IOException("The game or helper changed while compiling. No profile or publication was changed; rerun Setup.");
        await new TrainerPackageService(store).ExportAsync(generated.Profile, Path.Combine(options.Output, "Barotrauma.Extended.trainer.zip"));
        var summary = new
        {
            Mode = options.Apply ? "apply" : "dry-run", ProfileId = generated.Profile.Id, generated.Profile.DisplayName,
            Installation = options.Separate ? "separate" : "upgrade",
            Controls = generated.Profile.Controls.Count, CanonicalControls = ControlGenerator.Specs.Length,
            CompiledScripts = compilation.Count, ReplacedControls = generated.Replaced.Count, PreservedCustomControls = generated.Preserved.Count,
            RestoredPublishedIdentityToAuthoring = authored is null && published is not null, DataRoot = store.Root,
            Game = options.Game, Fingerprint = fingerprint, Helper = helperPath, HelperSha256 = helperHash,
            GameAssemblySha256 = gameAssemblySha256,
            PublicationSha256Before = Hash(publicationBefore),
            RuntimeActions = "None. Only memory.status and script.compile were sent to an isolated worker.",
            Package = Path.Combine(options.Output, "Barotrauma.Extended.trainer.zip")
        };
        await WriteAsync(Path.Combine(options.Output, "setup-summary.json"), summary);
        if (!options.Apply)
        {
            Console.WriteLine("DRY RUN complete. Review " + options.Output + ". No profile or publication was changed.");
            return;
        }
        EnsureRevision(publicationBefore, await ReadOptionalAsync(publicationPath), "The published trainer changed after preview. Rerun Setup.");
        string backup = Path.Combine(options.Output, "backup");
        Directory.CreateDirectory(backup);
        if (File.Exists(store.FilePath)) await File.WriteAllBytesAsync(Path.Combine(backup, "profiles.before.json"), await File.ReadAllBytesAsync(store.FilePath));
        if (File.Exists(store.BackupPath)) await File.WriteAllBytesAsync(Path.Combine(backup, "profiles.previous-backup.json"), await File.ReadAllBytesAsync(store.BackupPath));
        if (publicationBefore is not null) await File.WriteAllBytesAsync(Path.Combine(backup, "published.before.json"), publicationBefore);
        if (published is not null && !string.IsNullOrWhiteSpace(published.IconPath) && File.Exists(published.IconPath))
            File.Copy(published.IconPath, Path.Combine(backup, "published-icon" + Path.GetExtension(published.IconPath)));
        int index = document.Profiles.FindIndex(profile => profile.Id == generated.Profile.Id);
        if (index < 0) document.Profiles.Add(generated.Profile); else document.Profiles[index] = generated.Profile;
        await store.SaveAsync(document); // Enforces the revision observed by LoadAsync.
        try
        {
            EnsureRevision(publicationBefore, await ReadOptionalAsync(publicationPath), "The published trainer changed before publication. Authoring was saved; review the backup before retrying.");
            await publishedStore.PublishAsync(generated.Profile);
        }
        catch (Exception ex)
        {
            await WriteAsync(Path.Combine(options.Output, "apply-error.json"), new { AuthoringSaved = true, Published = false, Error = ex.Message, Backup = backup });
            throw new IOException("The authoring profile was saved, but publication failed. Exact prior files are in " + backup + ". " + ex.Message, ex);
        }
        await WriteAsync(Path.Combine(options.Output, "applied.json"), new { AppliedAt = DateTimeOffset.UtcNow, ProfileId = generated.Profile.Id, Controls = generated.Profile.Controls.Count, Backup = backup });
        Console.WriteLine("APPLIED and published " + generated.Profile.DisplayName + ". Backups: " + backup);
    }

    private static async Task<byte[]?> ReadOptionalAsync(string path) => File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
    private static string? Hash(byte[]? value) => value is null ? null : Convert.ToHexString(SHA256.HashData(value));
    private static void EnsureRevision(byte[]? expected, byte[]? current, string message)
    { if (Hash(expected) != Hash(current)) throw new IOException(message); }
    private static Task WriteAsync<T>(string path, T value) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, Json));
}
