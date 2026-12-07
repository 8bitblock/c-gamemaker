using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.TerrariaRange.Patching;

try { await Setup.RunAsync(args); }
catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); Environment.ExitCode = 1; }

internal static class Setup
{
    private static readonly Guid ProfileId = new("12f35554-4b93-4d1a-aec4-3399316c8362");
    private static readonly Guid BasicProfileId = new("06ca4527-42c9-4cfd-b332-3daddd7a3868");
    private static readonly Guid ToggleId = new("a6657e75-a231-4d55-9c12-874fd196b529");
    private static readonly Guid InspectId = new("bda70b6c-4f0a-48c2-9a79-e68c593d0b35");
    private static readonly JsonSerializerOptions Json = new(JsonDefaults.Options) { WriteIndented = true };
    private const string Marker = "// TrainerStudio.Terraria.Range v1";

    internal static async Task RunAsync(string[] args)
    {
        var options = Parse(args);
        string game = Full(options, "--game"), helper = Full(options, "--helper"), worker = Full(options, "--worker");
        string root = options.TryGetValue("--root", out string? value) ? Path.GetFullPath(value) : TrainerDataPaths.Root;
        bool apply = options.ContainsKey("--apply");
        foreach (string path in new[] { game, helper, worker })
            if (!File.Exists(path)) throw new FileNotFoundException("A required file is missing.", path);
        string sourceDirectory = Path.GetDirectoryName(game)!;
        string content = Path.Combine(sourceDirectory, "Content");
        if (!Directory.Exists(content)) throw new DirectoryNotFoundException("Terraria's Content directory is missing.");
        if (Hash(game) != RangePatcher.SupportedSourceSha256.ToUpperInvariant())
            throw new InvalidOperationException("This installer requires the verified Terraria 1.4.5.8 executable. Nothing was patched.");

        var store = new ProfileStore(root);
        var publications = new PublishedTrainerStore(root);
        var document = await store.LoadAsync();
        GameProfile? existing = document.Profiles.SingleOrDefault(profile => profile.Id == ProfileId);
        string versions = Path.GetFullPath(Path.Combine(root, "Terraria.Range", "versions"));
        if (existing is not null && !Path.GetFullPath(existing.ExecutablePath).StartsWith(versions + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The range profile ID is already used by another game. Its data was preserved.");
        GameProfile? source = existing ?? document.Profiles.SingleOrDefault(profile => profile.Id == BasicProfileId);
        if (source is null && File.Exists(Path.Combine(publications.PublishedRoot, BasicProfileId.ToString("D"), "trainer.json")))
            source = (await publications.LoadAsync(BasicProfileId)).Profile;

        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        string stage = Path.Combine(versions, stamp);
        string record = Path.Combine(root, "Terraria.Range", "install-records", stamp);
        if (stage.StartsWith(sourceDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a data folder outside the original Terraria installation.");
        Directory.CreateDirectory(stage);
        Directory.CreateDirectory(record);
        string patched = Path.Combine(stage, "Terraria.exe");
        Console.WriteLine("Preparing a separate Terraria copy: " + stage);
        var patch = RangePatcher.Patch(game, patched);
        await WriteAsync(Path.Combine(record, "patch.json"), patch);

        // Copy to new paths only. This setup never writes to the Steam installation.
        foreach (string file in Directory.EnumerateFiles(sourceDirectory))
        {
            string name = Path.GetFileName(file);
            if (Path.GetExtension(name).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("steam_appid.txt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Terraria.exe.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ChromaAppInfo.xml", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(stage, name), overwrite: false);
        }
        await CopyContentAsync(content, Path.Combine(stage, "Content"));
        if (Hash(game) != RangePatcher.SupportedSourceSha256.ToUpperInvariant())
            throw new IOException("Terraria changed during preparation. The staged copy was not registered.");
        if (options.TryGetValue("--runtime-check", out string? runtimeCheck))
        {
            var start = new ProcessStartInfo(Path.GetFullPath(runtimeCheck))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(patched);
            using var process = Process.Start(start) ?? throw new IOException("Could not start the isolated range-method check.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(), stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
            string transcript = await stdout + await stderr;
            await File.WriteAllTextAsync(Path.Combine(record, "runtime-check.txt"), transcript);
            if (process.ExitCode != 0) throw new InvalidOperationException("The actual Terraria range-method check failed; no profile was saved. See " + record);
            Console.WriteLine("PASS actual Terraria range-method checks.");
        }

        GameProfile profile = source is null ? new() : JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(source, Json), Json)!;
        var originalFiles = profile.Files;
        profile = profile with
        {
            Id = ProfileId, DisplayName = "Terraria Persistent Range", Archived = false,
            ExecutablePath = patched, LaunchExecutablePath = patched, LaunchArguments = "",
            WorkingDirectory = stage, ExpectedSha256 = Hash(patched), SourceRoot = "",
            Files = [], Helpers = [], Adapters = [], AutomaticHelperId = null, PointerCandidates = []
        };
        // Copy selected helpers so later changes to the original publication cannot remove them.
        foreach (var file in originalFiles.Where(file => file.IncludeInNextBuild && !file.BuilderOnly))
        {
            ProjectFileStore.Verify(file);
            var imported = await ProjectFileStore.ImportAsync(file.StoredPath, root, profile.Id, file.RelativePath);
            imported.ReferenceAliases = file.ReferenceAliases.Concat(new[] { file.StoredPath }).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(32).ToList();
            profile.Files.Add(imported);
        }
        string helperDirectory = Path.Combine(record, "helper");
        Directory.CreateDirectory(helperDirectory);
        string copiedHelper = Path.Combine(helperDirectory, Path.GetFileName(helper));
        File.Copy(helper, copiedHelper);
        var registered = await HelperArtifactStore.RegisterAsync(profile, helperDirectory, copiedHelper, root);
        profile.Controls.RemoveAll(control => control.Id == ToggleId || control.Id == InspectId ||
            control.Name.Equals("range ext", StringComparison.OrdinalIgnoreCase) && control.Script.Contains("me.blockRange = 15;", StringComparison.Ordinal));
        var toggle = new TrainerControl
        {
            Id = ToggleId, Name = "Extended reach (+15 tiles)", Kind = ControlKind.ScriptToggle,
            Script = Script(registered.Reference, 15), DisableScript = Script(registered.Reference, 0), TimeoutSeconds = 15
        };
        profile.Controls.Insert(0, toggle);
        profile.Controls.Insert(1, new TrainerControl
        {
            Id = InspectId, Name = "Check extended reach", Kind = ControlKind.Script,
            Script = Script(registered.Reference, null), TimeoutSeconds = 15
        });
        foreach (var control in profile.Controls) control.Recipe.SessionId = null;
        string? invalid = PublishedTrainerStore.PublicationError(profile);
        if (invalid is not null) throw new InvalidDataException(invalid);
        await WriteAsync(Path.Combine(record, "profile-preview.json"), profile);
        await File.WriteAllTextAsync(Path.Combine(record, "RangeOn.csx"), toggle.Script);
        await File.WriteAllTextAsync(Path.Combine(record, "RangeOff.csx"), toggle.DisableScript);
        await File.WriteAllTextAsync(Path.Combine(record, "RangeInspect.csx"), profile.Controls[1].Script);

        var results = new List<object>();
        await using (var compiler = new RpcClient(worker, killEntireProcessTree: true))
        {
            if ((await compiler.InvokeAsync<MemoryStatus>("memory.status")).Attached)
                throw new InvalidOperationException("The isolated compile worker unexpectedly has a game attached.");
            var assets = ProjectFileStore.CreateContext(profile, strict: true);
            foreach (var control in profile.Controls.Where(control => control.Kind is ControlKind.Script or ControlKind.ScriptToggle))
            {
                foreach (var part in control.Kind == ControlKind.ScriptToggle
                    ? new[] { (Side: "On", Code: control.Script), (Side: "Off", Code: control.DisableScript) }
                    : new[] { (Side: "Action", Code: control.Script) })
                {
                    var compiled = await compiler.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(part.Code, assets)).WaitAsync(TimeSpan.FromSeconds(45));
                    results.Add(new { control.Name, part.Side, compiled.Success, compiled.Diagnostics });
                    Console.WriteLine($"{(compiled.Success ? "PASS" : "FAIL")} {control.Name} ({part.Side})");
                    if (!compiled.Success)
                    {
                        await WriteAsync(Path.Combine(record, "compilation.json"), results);
                        throw new InvalidOperationException("Script compilation failed. No profile was saved; see " + record);
                    }
                }
            }
        }
        await WriteAsync(Path.Combine(record, "compilation.json"), results);
        await WriteAsync(Path.Combine(record, "installation.json"), new
        {
            ProfileId, Source = game, SourceSha256 = Hash(game), Executable = patched, Sha256 = Hash(patched),
            Helper = registered.Reference, Content = "Full local copy", Mode = apply ? "apply" : "preview",
            Note = "Game was not started or attached by setup. Steam files and original trainer profile were preserved."
        });
        if (!apply) { Console.WriteLine("Preview ready; no trainer profile saved. Records: " + record); return; }

        string backup = Path.Combine(record, "backup");
        Directory.CreateDirectory(backup);
        if (File.Exists(store.FilePath)) File.Copy(store.FilePath, Path.Combine(backup, "profiles.json"));
        if (File.Exists(store.BackupPath)) File.Copy(store.BackupPath, Path.Combine(backup, "profiles.json.bak"));
        string publication = Path.Combine(publications.PublishedRoot, ProfileId.ToString("D"), "trainer.json");
        if (File.Exists(publication)) File.Copy(publication, Path.Combine(backup, "publication.json"));
        int index = document.Profiles.FindIndex(item => item.Id == ProfileId);
        if (index < 0) document.Profiles.Add(profile); else document.Profiles[index] = profile;
        await store.SaveAndFinalizeAsync(document, async () => { await publications.PublishAsync(profile); });
        Console.WriteLine("Installed and published Terraria Persistent Range.");
        Console.WriteLine("Save and exit the running game, then launch this profile and load your world.");
        Console.WriteLine("Records and rollback copies: " + record);
    }

    private static string Script(string reference, int? tiles) => $$"""
        #r "{{reference}}"
        {{Marker}}
        Cancellation.ThrowIfCancellationRequested();

        var range = new TerrariaPlayerRange(Api);
        {{(tiles.HasValue ? $"range.ExtraTiles = {tiles.Value};" : "")}}
        Log($"Extra player reach: {range.ExtraTiles} tiles");
        ReportState("terraria.playerRange", "Extra player reach", range.ExtraTiles.ToString());
        """;

    private static async Task CopyContentAsync(string source, string destination)
    {
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(source, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            string relative = Path.GetRelativePath(source, path);
            string target = Path.GetFullPath(Path.Combine(destination, relative));
            if (!target.StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Content file escaped the staging directory.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await input.CopyToAsync(output);
            if (++count % 4000 == 0) Console.WriteLine($"Copied {count} content files.");
        }
        Console.WriteLine($"Content ready ({count} files).");
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (key == "--apply") { result.Add(key, "true"); continue; }
            if (key is not ("--game" or "--helper" or "--worker" or "--root" or "--runtime-check") || ++i >= args.Length)
                throw new ArgumentException("Use --game Terraria.exe --helper Terraria.Range.Client.dll --worker TrainerStudio.TrainerWorker.exe [--root directory] [--runtime-check checker.exe] [--apply].");
            result.Add(key, args[i]);
        }
        return result;
    }
    private static string Full(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out string? value) ? Path.GetFullPath(value) : throw new ArgumentException("Missing " + key);
    private static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    private static Task WriteAsync<T>(string path, T data) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(data, Json));
}
