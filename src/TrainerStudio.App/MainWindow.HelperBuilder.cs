using System.IO;
using System.Windows;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void CreateHelper_Click(object sender, RoutedEventArgs e) => await Run(() => CreateHelperCoreAsync(false));
    private async void DiscoverGameFields_Click(object sender, RoutedEventArgs e) => await Run(() => CreateHelperCoreAsync(true));

    private async Task CreateHelperCoreAsync(bool discover, ManagedGameCatalog? preloadedCatalog = null, Func<Task>? verifyCatalog = null)
    {
        if (!discover && preloadedCatalog is null)
        {
            await CreateReadyHelperAsync();
            return;
        }
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            if (verifyCatalog is not null) await verifyCatalog();
            var profile = Clone(RequireProfile());
            TrainerControl? current = editingControl is { Kind: not (ControlKind.Script or ControlKind.ScriptToggle) } ? ReadControlEditor() : null;
            MemoryModules? modules = null;
            if (ProfileAttached)
            {
                var identity = session.MemoryState!.SessionId;
                modules = await session.RequireTrainer().InvokeAsync<MemoryModules>("memory.modules");
                if (modules.SessionId != identity || session.MemoryState?.SessionId != identity)
                    throw new InvalidOperationException("The attachment changed. Create the helper again.");
            }
            var plan = AutomaticTrainerHelperBuilder.Build(profile, current, modules?.Items, modules?.SessionId);
            if (preloadedCatalog is not null || discover || plan.Definition.Fields.Count == 0)
            {
                Notify("Reading game type and field names from compiled assemblies…");
                var catalog = preloadedCatalog ?? await ManagedGameDiscovery.DiscoverAsync(profile.ExecutablePath);
                if (catalog.Candidates.Count > 0 || catalog.Collections.Count > 0 || discover)
                {
                    ManagedHelperLibraryBuild? libraryBuild = null;
                    if (!discover && preloadedCatalog is null && catalog.Candidates.Count > 0)
                    {
                        Notify($"Compiling the discovered game API: {catalog.Candidates.Count:N0} named values…");
                        libraryBuild = await BuildLibrary(catalog);
                    }
                    var browser = new ManagedGameDiscoveryWindow(catalog, profile.DisplayName,
                        async candidate =>
                        {
                            if (selectedProfile?.Id != profile.Id || !ProfileAttached) throw new InvalidOperationException("Attach this game's running process in Maker to read a discovered value.");
                            var identity = session.MemoryState!.SessionId;
                            var attachedWorker = session.Trainer;
                            var value = await session.ReadManagedAsync(new(candidate.Recipe, SessionId: identity));
                            if (selectedProfile?.Id != profile.Id || session.MemoryState?.SessionId != identity || value.SessionId != identity || !ReferenceEquals(attachedWorker, session.Trainer)) throw new InvalidOperationException("The project or attachment changed during the read.");
                            return value;
                        }, BuildLibrary, type => ManagedGameDiscovery.DiscoverAsync(profile.ExecutablePath, options: new() { TargetTypeFilter = type.FullName, TargetModuleFilter = type.Module }), libraryBuild,
                        async request =>
                        {
                            if (selectedProfile?.Id != profile.Id || !ProfileAttached) throw new InvalidOperationException("Attach this game's running process to browse its inventory and entities.");
                            var identity = session.MemoryState!.SessionId; var attachedWorker = session.RequireTrainer();
                            var page = await attachedWorker.InvokeAsync<ManagedCollectionResult>("managed.collection", request with { SessionId = identity });
                            if (selectedProfile?.Id != profile.Id || session.MemoryState?.SessionId != identity || page.SessionId != identity || !ReferenceEquals(attachedWorker, session.Trainer))
                                throw new InvalidOperationException("The project or attachment changed during collection inspection.");
                            return page;
                        }) { Owner = this };
                    browser.ShowDialog();
                    if (browser.SelectedDefinition is not { } selected)
                    {
                        if (libraryBuild is not null) Notify("The discovered game API DLL is ready: " + libraryBuild.DllPath);
                        return;
                    }
                    plan = new(selected, []);
                }

                async Task<ManagedHelperLibraryBuild> BuildLibrary(ManagedGameCatalog found)
                {
                    var result = await ManagedHelperLibraryGenerator.BuildAsync(found, profile.DisplayName,
                        Path.Combine(store.Root, "helpers", profile.Id.ToString("D"), "managed-api"));
                    await RegisterGeneratedFilesAsync(profile.Id, result.Directory);
                    return result;
                }
            }
            var worker = modules is null ? null : session.RequireTrainer();
            bool accepted = modules is not null && string.Equals(profile.ExpectedSha256,
                await FingerprintAsync(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase);
            var prepared = await AutomaticHelperPreparation.PrepareAsync(plan.Definition, modules?.SessionId, accepted,
                async request =>
                {
                    if (!ProfileAttached || session.MemoryState?.SessionId != request.SessionId || !ReferenceEquals(worker, session.Trainer))
                        throw new InvalidOperationException("The attachment changed. Create the helper again.");
                    return await worker!.InvokeAsync<CreatedSignature>("memory.createSignature", request);
                }, Notify);
            var definition = prepared.Definition;
            if (modules is not null && (session.MemoryState?.SessionId != modules.SessionId || !ReferenceEquals(worker, session.Trainer)))
                throw new InvalidOperationException("The attachment changed. Create the helper again.");
            Notify("Creating and compiling your helper locally…");
            var built = await TrainerHelperGenerator.BuildDllAsync(definition,
                Path.Combine(store.Root, "helpers", profile.Id.ToString("D"), "generated"));
            await RegisterGeneratedFilesAsync(profile.Id, built.Directory);
            var control = TrainerHelperGenerator.GenerateControl(definition);
            string script = control.Script;
            await session.EnsureTrainerAsync();
            var compiled = await session.Trainer!.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
            if (!compiled.Success)
            {
                ShowScriptDiagnostics(compiled);
                throw new InvalidOperationException("The generated helper could not compile. Your existing controls were preserved.");
            }
            if (selectedProfile?.Id != profile.Id) throw new InvalidOperationException("The selected project changed. Create the helper in the intended project.");
            if (verifyCatalog is not null) await verifyCatalog();
            profile = Clone(RequireProfile());
            int existing = profile.Helpers.FindIndex(helper => helper.Id == definition.Id);
            if (existing < 0) profile.Helpers.Add(definition); else profile.Helpers[existing] = definition;
            profile.AutomaticHelperId = definition.Id;
            string baseName = definition.ClassName + " · Starter";
            string name = baseName; int suffix = 2;
            while (profile.Controls.Any(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name = baseName + " " + suffix++;
            control.Name = name;
            profile.Controls.Add(control);
            await CommitProfileAsync(profile);
            RefreshControlList(control.Id); ResetControlEditor(control); RenderControls();
            ShowPage(2); ScriptTab.IsSelected = true; ShowScriptDiagnostics(compiled);
            string compatibility = TrainerCompatibility.CanRevalidate(control)
                ? "Update checks enabled: this saved starter can run on a changed build after its named fields/signatures and values pass read-only checks.\n"
                : "This starter requires an accepted build. Use Edit helper to create an action for an individual signature-backed value.\n";
            ScriptOutput.Text = $"Helper created, compiled, and saved: {definition.ClassName}\n" +
                $"{definition.Fields.Count} named values included. Type trainer. in the script to explore its methods.\n" +
                (definition.Fields.Count == 0 ? "No game values have been mapped yet. Generic Read<T> and Set<T> accept an address recipe; save discovered values to add named methods.\n" : "Run the starter to inspect values, or use Edit helper to generate individual actions with update checks. Managed fields support Read/Set/Add/Toggle; booleans omit Add and readonly fields only allow Read. Freeze is for raw-memory recipes.\n") +
                compatibility + "Renamed/retyped fields or missing/ambiguous signatures can still need repair. Editing a generated script removes its automatic update eligibility.\n" +
                (prepared.Details.Count == 0 ? "" : "Value preparation:\n• " + string.Join("\n• ", prepared.Details) + "\n") +
                $"DLL: {built.DllPath}\nSource and examples: {built.Directory}" +
                (plan.SkippedReasons.Count == 0 ? "" : "\nNot imported:\n• " + string.Join("\n• ", plan.SkippedReasons));
            try { await File.WriteAllTextAsync(Path.Combine(built.Directory, "Compatibility.txt"), ScriptOutput.Text); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { ScriptOutput.Text += "\nThe helper is saved, but its optional text report could not be written: " + ex.Message; }
            Notify("Helper ready. Its saved starter module is open; nothing has executed. Type trainer. for autocomplete.");
        }
        finally { SetEditorBusy(false); }
    }

    internal Func<TrainerHelperBuilderWindow, bool?>? HelperBuilderDialog { get; set; }
    private async void HelperBuilder_Click(object sender, RoutedEventArgs e) => await Run(() => OpenHelperBuilderAsync());
    private async Task OpenHelperBuilderAsync(TrainerControl? suppliedSeed = null, Func<Task>? verifySeed = null)
    {
        if (!await PrepareProjectActionAsync()) return;
        // Keep the editor locked through module discovery, the modal builder, and
        // applying its result so an awaited operation cannot replace newer edits.
        SetEditorBusy(true);
        try
        {
            if (verifySeed is not null) await verifySeed();
            var owner = RequireProfile().Id;
            TrainerControl? seed = suppliedSeed is not null ? Clone(suppliedSeed) : editingControl is { Kind: not (ControlKind.Script or ControlKind.ScriptToggle) } ? ReadControlEditor() : null;
            if (seed?.Recipe.Kind == AddressKind.Absolute)
            {
                if (seed.Recipe.Address == 0 || seed.Recipe.SessionId != session.MemoryState?.SessionId || !ProfileAttached) seed = null;
                else
                {
                    var memoryId = session.MemoryState!.SessionId;
                    var modules = await session.RequireTrainer().InvokeAsync<MemoryModules>("memory.modules");
                    if (selectedProfile?.Id != owner || session.MemoryState?.SessionId != memoryId) throw new InvalidOperationException("The project or attachment changed. Open Helper builder again.");
                    if (MemoryModule.RecipeForAddress(modules.Items, seed.Recipe.Address, seed.ValueKind) is { } moduleRecipe)
                        seed.Recipe = moduleRecipe;
                }
            }
            var builder = new TrainerHelperBuilderWindow(Clone(RequireProfile()), seed,
                async definition =>
                {
                    if (verifySeed is not null) await verifySeed();
                    if (selectedProfile?.Id != owner) throw new InvalidOperationException("The helper's project is no longer selected.");
                    var profile = Clone(RequireProfile());
                    int index = profile.Helpers.FindIndex(x => x.Id == definition.Id);
                    if (index < 0) profile.Helpers.Add(definition); else profile.Helpers[index] = definition;
                    await CommitProfileAsync(profile);
                },
                async field =>
                {
                    if (selectedProfile?.Id != owner || !ProfileAttached) throw new InvalidOperationException("Attach this project's game in Maker, then reopen Helper builder to check its values.");
                    var worker = session.RequireTrainer(); var identity = session.MemoryState!.SessionId;
                    if (field.Managed is { } managed)
                    {
                        var value = await session.ReadManagedAsync(new(managed, Minimum: field.Minimum, Maximum: field.Maximum, SessionId: identity));
                        if (selectedProfile?.Id != owner || session.MemoryState?.SessionId != identity || !ReferenceEquals(worker, session.Trainer)) throw new InvalidOperationException("The attachment changed. Check the value again.");
                        return new HelperValueCheck(identity!.Value, 0, value.Value);
                    }
                    var resolved = await worker.InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(field.Recipe));
                    if (resolved.SessionId != identity) throw new InvalidOperationException("The attachment changed during resolution.");
                    var read = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(resolved.Address, field.ValueKind, identity));
                    if (selectedProfile?.Id != owner || session.MemoryState?.SessionId != identity || !ReferenceEquals(worker, session.Trainer)) throw new InvalidOperationException("The attachment changed. Check the value again.");
                    return new HelperValueCheck(identity!.Value, read.Address, read.Value);
                }, seedNewHelper: suppliedSeed is not null, exported: build => RegisterGeneratedFilesAsync(owner, build.Directory)) { Owner = IsLoaded ? this : null };
            if (HelperBuilderDialog is { } dialog) dialog(builder); else builder.ShowDialog();
            if (builder.GeneratedControl is { } control)
            {
                if (verifySeed is not null) await verifySeed();
                if (selectedProfile?.Id != owner) throw new InvalidOperationException("The selected project changed; reopen its saved helper to generate the control again.");
                RefreshControlList(); ResetControlEditor(control); editorBaseline = ""; EditorChanged();
                ShowPage(2); ScriptTab.IsSelected = true;
                Notify("Generated a script draft. Compile, test, and Save to control, then Publish to Launcher. No code has run.");
            }
        }
        finally { SetEditorBusy(false); }
    }
}
