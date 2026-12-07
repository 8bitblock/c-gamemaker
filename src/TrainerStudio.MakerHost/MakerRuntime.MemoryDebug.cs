using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed record MakerMemoryRequest(Guid ProjectId, Guid? SessionId = null, string Address = "",
    ValueKind ValueKind = ValueKind.Int32, string Value = "0", ScanComparison Comparison = ScanComparison.Exact,
    string StartAddress = "", string EndAddress = "", int MaximumResults = 2_000_000,
    bool Aligned = true, bool WritableOnly = true, string ModulePath = "", int Offset = 0,
    Guid? SearchId = null, int MaximumDepth = 3, int MaximumOffset = 2048, int BudgetMiB = 128,
    AddressRecipe? Recipe = null, IReadOnlyList<AddressRecipe>? Recipes = null, bool CapturePattern = false);

public sealed record MakerDebugRequest(Guid ProjectId, int? ProcessId = null, long? Generation = null,
    int ThreadId = 0, int FrameId = 0, int Reference = 0, string Kind = "over", string Expression = "",
    string Path = "", int Line = 1, string Filter = "", int Start = 0, int MethodToken = 0,
    int IlOffset = 0, Guid? BreakpointId = null, DebuggerPreferences? Preferences = null, string? SourceChecksum = null);

public sealed partial class MakerRuntime
{
    private Guid? makerDebugProject;
    private readonly Dictionary<Guid, int> makerBoundBreakpoints = [];
    private DebuggerPreferencesStore? makerDebuggerPreferences;

    private async Task<object?> DispatchMemoryDebugAsync(RpcRequest request)
    {
        // Scan and pointer workers start bounded background jobs and acknowledge immediately;
        // cancellation is routed independently so it never waits for a completed scan.
        await sessionGate.WaitAsync();
        try
        {
            if (request.Method.StartsWith("maker.memory.", StringComparison.Ordinal))
                return await DispatchMakerMemoryAsync(request.Method, request.Read<MakerMemoryRequest>());
            return await DispatchMakerDebuggerAsync(request.Method, request.Read<MakerDebugRequest>());
        }
        finally { sessionGate.Release(); }
    }

    public static ulong ParseMakerAddress(string text)
    {
        string value = text.Trim();
        if (value.Length == 0) return 0;
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            : ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private async Task<object?> DispatchMakerMemoryAsync(string method, MakerMemoryRequest request)
    {
        var profile = await ProjectAsync(request.ProjectId);
        if (attachedProject != profile.Id || session.MemoryState is not { Attached: true, SessionId: { } sessionId })
            throw new InvalidOperationException("Attach this project's process before using memory tools.");
        if (request.SessionId != sessionId) throw new InvalidOperationException("The attachment changed. Refresh this tool before continuing.");
        var worker = session.RequireTrainer();
        void RequireCurrent()
        {
            if (attachedProject != profile.Id || session.MemoryState?.SessionId != sessionId || !ReferenceEquals(worker, session.Trainer))
                throw new InvalidOperationException("The attachment changed. Discard these results and refresh the tool.");
        }
        switch (method)
        {
            case "maker.memory.modules":
                var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
                RequireCurrent();
                return new { modules.SessionId, items = modules.Items.Select(m => new { m.Name, m.Path, address = $"0x{m.Address:X}", m.Size }) };
            case "maker.memory.scan":
                MemoryModule? module = null;
                if (!string.IsNullOrEmpty(request.ModulePath))
                {
                    var catalog = await worker.InvokeAsync<MemoryModules>("memory.modules");
                    RequireCurrent();
                    module = catalog.Items.FirstOrDefault(m => string.Equals(m.Path, request.ModulePath, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("The selected module is no longer loaded. Refresh modules.");
                }
                var options = ScanOptions.Create(request.ValueKind, request.Comparison, request.Value,
                    request.StartAddress, request.EndAddress, request.MaximumResults.ToString(CultureInfo.InvariantCulture),
                    request.Aligned, request.WritableOnly, module);
                return await worker.InvokeAsync<ScanStarted>("memory.scan", options);
            case "maker.memory.refine":
                return await worker.InvokeAsync<ScanStarted>("memory.refine", new RefineScanRequest(request.Comparison, request.Value));
            case "maker.memory.cancel": return await worker.InvokeAsync<OperationResult>("memory.cancel");
            case "maker.memory.results":
                var results = await worker.InvokeAsync<ScanResults>("memory.results", new ScanResultsRequest(Math.Max(0, request.Offset), 100));
                RequireCurrent();
                return new { sessionId, results.ScanId, results.Total, results.Running, results.Truncated,
                    items = results.Items.Select(v => new { address = $"0x{v.Address:X}", v.Value, v.ValueKind }) };
            case "maker.memory.read":
                var read = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(ParseMakerAddress(request.Address), request.ValueKind, sessionId));
                RequireCurrent(); return new { address = $"0x{read.Address:X}", read.Value, read.ValueKind, sessionId };
            case "maker.memory.write":
                return await worker.InvokeAsync<OperationResult>("memory.write", new MemoryWriteRequest(ParseMakerAddress(request.Address), request.Value, request.ValueKind, sessionId));
            case "maker.memory.resolve":
                var resolved = await worker.InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(request.Recipe ?? throw new ArgumentException("Choose an address recipe.")));
                RequireCurrent(); return new { address = $"0x{resolved.Address:X}", resolved.SessionId };
            case "maker.memory.moduleRecipe":
            {
                if (!Enum.IsDefined(request.ValueKind)) throw new ArgumentException("Choose a numeric value type.");
                ulong liveAddress = ParseMakerAddress(request.Address);
                var catalog = await worker.InvokeAsync<MemoryModules>("memory.modules");
                if (catalog.SessionId != sessionId) throw new InvalidOperationException("The attachment changed. Check the address again.");
                var reusable = MemoryModule.RecipeForAddress(catalog.Items, liveAddress, request.ValueKind)
                    ?? throw new ArgumentException("The value must fit inside one loaded module. For a heap address, find a pointer path in Memory scanner.");
                var checkedAddress = await worker.InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(reusable));
                if (checkedAddress.SessionId != sessionId || checkedAddress.Address != liveAddress) throw new InvalidOperationException("The module moved. Check the address again.");
                var sample = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(liveAddress, request.ValueKind, sessionId));
                RequireCurrent();
                return new { recipe = reusable, sample.Value, sessionId };
            }
            case "maker.memory.pointerSearch":
                if (request.BudgetMiB is < 1 or > 512) throw new ArgumentException("Pointer search budget must be 1–512 MiB.");
                return await worker.InvokeAsync<PointerSearchStarted>("memory.pointerSearch", new PointerSearchRequest(ParseMakerAddress(request.Address), sessionId,
                    request.MaximumDepth, request.MaximumOffset, request.BudgetMiB * 1024L * 1024, 100, 20,
                    ParseMakerAddress(request.StartAddress), ParseMakerAddress(request.EndAddress)));
            case "maker.memory.pointerRescan":
                if (profile.PointerCandidates.Count == 0) throw new InvalidOperationException("Save pointer candidates before rescanning after a restart.");
                return await worker.InvokeAsync<PointerSearchStarted>("memory.pointerRescan", new PointerRescanRequest(ParseMakerAddress(request.Address), sessionId, profile.PointerCandidates));
            case "maker.memory.pointerResults":
                var pointerResults = await worker.InvokeAsync<PointerSearchSnapshot>("memory.pointerResults", new PointerSearchResultsRequest(request.SearchId, Math.Max(0, request.Offset), 100));
                RequireCurrent();
                if (pointerResults.SessionId is { } resultSession && resultSession != sessionId) throw new InvalidOperationException("These pointer results belong to an earlier attachment.");
                return new { pointerResults.SearchId, pointerResults.SessionId, targetAddress = $"0x{pointerResults.TargetAddress:X}",
                    pointerResults.State, pointerResults.Running, pointerResults.BytesScanned, pointerResults.IndexedPointers,
                    pointerResults.Total, pointerResults.Truncated, pointerResults.UnreadableBytes, pointerResults.Error,
                    candidates = pointerResults.Candidates.Select(c => new { c.Recipe, address = $"0x{c.ResolvedAddress:X}", c.Dereferences, c.Description }) };
            case "maker.memory.pointerCancel":
                return await worker.InvokeAsync<OperationResult>("memory.pointerCancel", new PointerSearchCancelRequest(request.SearchId, sessionId));
            case "maker.memory.savePointers":
                var snapshot = await worker.InvokeAsync<PointerSearchSnapshot>("memory.pointerResults", new PointerSearchResultsRequest(request.SearchId));
                RequireCurrent();
                if (snapshot.Running || snapshot.SessionId != sessionId || snapshot.SearchId != request.SearchId || snapshot.Candidates.Count == 0)
                    throw new InvalidOperationException("Complete a pointer search before saving its candidates.");
                if (!string.IsNullOrWhiteSpace(request.Address) && ParseMakerAddress(request.Address) != snapshot.TargetAddress)
                    throw new InvalidOperationException("The target changed. Search again before saving these candidates.");
                await EditProjectAsync(profile.Id, copy => copy.PointerCandidates = snapshot.Candidates.Select(c => c.Recipe).Take(100).ToList());
                return new OperationResult(true, $"Saved {snapshot.Candidates.Count} pointer candidates. Restart, find the new address, and rescan saved paths.");
            case "maker.memory.promote":
                var address = ParseMakerAddress(request.Address);
                var recipe = request.Recipe ?? new AddressRecipe { Kind = AddressKind.Absolute, Address = address, SessionId = sessionId };
                string initialValue;
                if (request.CapturePattern)
                {
                    var capture = await worker.InvokeAsync<CreatedSignature>("memory.createSignature", new CreateSignatureRequest(recipe, request.ValueKind, sessionId, address));
                    if (capture.SessionId != sessionId) throw new InvalidOperationException("The attachment changed during pattern capture.");
                    if (capture.Recipe is null || capture.Value is null) throw new InvalidOperationException(capture.Message);
                    recipe = capture.Recipe;
                    initialValue = capture.Value;
                }
                else
                {
                    var check = await worker.InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(recipe));
                    if (check.SessionId != sessionId || check.Address != address) throw new InvalidOperationException("This recipe no longer reaches the selected value. Search again.");
                    var value = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(address, request.ValueKind, sessionId));
                    initialValue = value.Value;
                }
                RequireCurrent();
                return new TrainerControl { Name = $"Value {profile.Controls.Count + 1}", Kind = ControlKind.Button, Recipe = recipe, ValueKind = request.ValueKind, Value = initialValue };
            default: throw new ArgumentException($"Unknown Maker memory action: {method}");
        }
    }

    private async Task<object?> DispatchMakerDebuggerAsync(string method, MakerDebugRequest request)
    {
        var profile = await ProjectAsync(request.ProjectId);
        var preferencesStore = makerDebuggerPreferences ??= new(store.Root);
        if (method == "maker.debug.preferences") return await preferencesStore.LoadAsync(profile.Id);
        if (method == "maker.debug.savePreferences")
        {
            var old = await preferencesStore.LoadAsync(profile.Id);
            var incoming = request.Preferences ?? throw new ArgumentException("Debugger preferences are required.");
            old.BreakOnThrown = incoming.BreakOnThrown;
            old.Watches = incoming.Watches.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.Ordinal).Take(100).ToList();
            await preferencesStore.SaveAsync(profile.Id, old);
            if (makerDebugProject == profile.Id && session.Debugger?.IsAlive == true)
                await session.RequireDebugger().InvokeAsync<OperationResult>("debug.exceptions", new DebugExceptionRequest(old.BreakOnThrown));
            return old;
        }
        if (method == "maker.debug.status") return new { projectId = makerDebugProject, state = session.DebugState,
            capabilities = makerDebugProject == profile.Id && session.Debugger?.IsAlive == true
                ? await session.RequireDebugger().InvokeAsync<DebugCapabilities>("debug.capabilities") : null };
        if (method is "maker.debug.attach" or "maker.debug.launch")
        {
            var preferences = await preferencesStore.LoadAsync(profile.Id);
            makerDebugProject = null; makerBoundBreakpoints.Clear();
            if (method == "maker.debug.attach")
            {
                var matching = (await Task.Run(ProcessCatalog.Read)).Where(p => string.Equals(p.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase)).ToArray();
                var target = request.ProcessId is { } pid ? matching.FirstOrDefault(p => p.ProcessId == pid)
                    : matching.Length == 1 ? matching[0] : null;
                if (target is null) throw new InvalidOperationException(matching.Length > 1 ? "Select one of this game's running processes." : "Start this project's executable before attaching the debugger.");
                await session.AttachDebuggerAsync(target, profile, new DebugExceptionRequest(preferences.BreakOnThrown));
            }
            else await session.LaunchDebuggerAsync(profile, new DebugExceptionRequest(preferences.BreakOnThrown));
            if (session.MemoryState?.Attached != true) { InvalidateWindowAttachment(); attachedFingerprint = null; }
            makerDebugProject = profile.Id;
            foreach (var breakpoint in preferences.Breakpoints) await BindMakerBreakpointAsync(breakpoint);
            return new { projectId = makerDebugProject, state = await session.RequireDebugger().InvokeAsync<DebugState>("debug.state"),
                capabilities = await session.RequireDebugger().InvokeAsync<DebugCapabilities>("debug.capabilities") };
        }
        if (method == "maker.debug.source")
        {
            string path = Path.GetFullPath(request.Path);
            if (!new[] { ".cs", ".vb", ".fs", ".txt", ".cpp", ".h" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Choose an original source file.");
            return await DebugSourceFile.ReadAsync(path, request.SourceChecksum);
        }
        if (method == "maker.debug.breakpoints")
        {
            var saved = await preferencesStore.LoadAsync(profile.Id);
            DebugBreakpoint[] bound = makerDebugProject == profile.Id && session.Debugger?.IsAlive == true
                ? await session.RequireDebugger().InvokeAsync<DebugBreakpoint[]>("debug.breakpoints.list") : [];
            return saved.Breakpoints.Select(b => new { b.Id, b.Path, b.Line, b.MethodToken, b.IlOffset,
                bound = makerBoundBreakpoints.TryGetValue(b.Id, out int runtimeId) && bound.Any(p => p.Id == runtimeId && p.Bound),
                message = makerBoundBreakpoints.TryGetValue(b.Id, out runtimeId) ? bound.FirstOrDefault(p => p.Id == runtimeId)?.Message ?? "Saved; attach to bind" : "Saved; attach to bind" });
        }
        if (method is "maker.debug.setBreakpoint" or "maker.debug.methodBreakpoint" or "maker.debug.removeBreakpoint")
        {
            var saved = await preferencesStore.LoadAsync(profile.Id);
            if (method == "maker.debug.removeBreakpoint")
            {
                if (request.BreakpointId is not { } id) throw new ArgumentException("Select a saved breakpoint.");
                if (makerDebugProject == profile.Id && makerBoundBreakpoints.TryGetValue(id, out int runtimeId) && session.Debugger?.IsAlive == true)
                    await session.RequireDebugger().InvokeAsync<OperationResult>("debug.breakpoints.remove", new DebugRemoveBreakpointRequest(runtimeId));
                saved.Breakpoints.RemoveAll(b => b.Id == id); makerBoundBreakpoints.Remove(id);
                await preferencesStore.SaveAsync(profile.Id, saved);
                return new OperationResult(true, "Breakpoint removed.");
            }
            string path = Path.GetFullPath(request.Path);
            bool isMethod = method == "maker.debug.methodBreakpoint";
            var definition = new SavedDebugBreakpoint { Path = path, Line = request.Line, MethodToken = isMethod ? request.MethodToken : 0, IlOffset = request.IlOffset };
            if (isMethod)
            {
                RequireMakerDebugger(profile.Id);
                var loaded = await session.RequireDebugger().InvokeAsync<DebugModule[]>("debug.modules");
                if (!loaded.Any(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Choose a loaded module.");
                definition.ModuleSha256 = await MakerDebugModuleHashAsync(path);
            }
            else
            {
                if (request.Line < 1 || !File.Exists(path)) throw new ArgumentException("Choose a source file and an existing line.");
                if (new FileInfo(path).Length > DebugSourceFile.MaximumBytes || request.Line > File.ReadLines(path).Count()) throw new ArgumentException("The source line does not exist or the file exceeds 4 MiB.");
            }
            if (saved.Breakpoints.Any(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && b.Line == definition.Line && b.MethodToken == definition.MethodToken && b.IlOffset == definition.IlOffset))
                return new OperationResult(true, "That breakpoint is already saved.");
            saved.Breakpoints.Add(definition); await preferencesStore.SaveAsync(profile.Id, saved);
            if (makerDebugProject == profile.Id && session.Debugger?.IsAlive == true) await BindMakerBreakpointAsync(definition);
            return new OperationResult(true, "Breakpoint saved. Source breakpoints bind only when symbols match.");
        }
        RequireMakerDebugger(profile.Id);
        var worker = session.RequireDebugger();
        if (method is "maker.debug.stack" or "maker.debug.locals" or "maker.debug.evaluate" or "maker.debug.children" or "maker.debug.continue" or "maker.debug.step")
        {
            var current = await worker.InvokeAsync<DebugState>("debug.state");
            if (current.Status != "Stopped" || request.Generation != current.Generation)
                throw new InvalidOperationException("The paused frame expired. Pause again and select a current frame.");
        }
        object? result;
        switch (method)
        {
            case "maker.debug.detach": await session.DetachDebuggerAsync(); makerDebugProject = null; makerBoundBreakpoints.Clear(); return new OperationResult(true, "Debugger detached; target left running.");
            case "maker.debug.pause": await session.PauseAsync(); return new OperationResult(true);
            case "maker.debug.continue": await session.ContinueAsync(); return new OperationResult(true);
            case "maker.debug.step":
                if (request.Kind is not ("into" or "over" or "out")) throw new ArgumentException("Choose step into, over, or out.");
                return await worker.InvokeAsync<OperationResult>("debug.step", new DebugStepRequest(request.Kind, request.ThreadId == 0 ? null : request.ThreadId));
            case "maker.debug.threads": result = await worker.InvokeAsync<DebugThread[]>("debug.threads"); break;
            case "maker.debug.stack": result = await worker.InvokeAsync<DebugFrame[]>("debug.stack", new DebugStackRequest(request.ThreadId, Math.Max(0, request.Start))); break;
            case "maker.debug.locals": result = await worker.InvokeAsync<DebugValue[]>("debug.locals", new DebugLocalsRequest(request.FrameId)); break;
            case "maker.debug.evaluate": result = await worker.InvokeAsync<DebugValue>("debug.evaluate", new DebugEvaluateRequest(request.FrameId, request.Expression)); break;
            case "maker.debug.children": result = await worker.InvokeAsync<DebugValue[]>("debug.children", new DebugChildrenRequest(request.Reference, Math.Max(0, request.Start))); break;
            case "maker.debug.modules": result = await worker.InvokeAsync<DebugModule[]>("debug.modules"); break;
            case "maker.debug.methods": result = await worker.InvokeAsync<DebugMethod[]>("debug.methods", new DebugMethodsRequest(request.Path, request.Filter, Math.Max(0, request.Start))); break;
            default: throw new ArgumentException($"Unknown Maker debugger action: {method}");
        }
        if (request.Generation is { } generation && method is "maker.debug.stack" or "maker.debug.locals" or "maker.debug.evaluate" or "maker.debug.children")
        {
            var current = await worker.InvokeAsync<DebugState>("debug.state");
            if (current.Status != "Stopped" || generation != current.Generation || !ReferenceEquals(worker, session.Debugger))
                throw new InvalidOperationException("The debugger resumed before inspection completed. Select a current paused frame.");
        }
        return result;
    }

    private void RequireMakerDebugger(Guid projectId)
    {
        if (makerDebugProject != projectId || session.Debugger?.IsAlive != true)
            throw new InvalidOperationException("Attach or launch this project in the debugger first.");
    }

    private async Task BindMakerBreakpointAsync(SavedDebugBreakpoint definition)
    {
        try
        {
            if (definition.IsMethod && (string.IsNullOrEmpty(definition.ModuleSha256) || !string.Equals(definition.ModuleSha256,
                    await MakerDebugModuleHashAsync(definition.Path), StringComparison.Ordinal)))
                throw new InvalidOperationException("The module changed. Select the method again before binding.");
            var worker = session.RequireDebugger();
            var breakpoint = definition.IsMethod
                ? await worker.InvokeAsync<DebugBreakpoint>("debug.breakpoints.method", new DebugMethodBreakpointRequest(definition.Path, definition.MethodToken, definition.IlOffset))
                : await worker.InvokeAsync<DebugBreakpoint>("debug.breakpoints.set", new DebugBreakpointRequest(definition.Path, definition.Line));
            makerBoundBreakpoints[definition.Id] = breakpoint.Id;
        }
        catch (Exception ex) { await emit("maker.log", $"Breakpoint {Path.GetFileName(definition.Path)}: {ex.GetBaseException().Message}"); }
    }

    private static async Task<string> MakerDebugModuleHashAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }
}
