using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Mono.Debugger.Soft;
using TrainerStudio.Core;
using MonoFrame = Mono.Debugger.Soft.StackFrame;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TrainerStudio.MonoTests")]

namespace TrainerStudio.DebugWorker;

/// <summary>A cooperative Mono soft-debugger session; it never injects an agent into a running process.</summary>
internal sealed class MonoDebugSession(Action<DebugState> changed) : IDebugSession
{
    private readonly object gate = new();
    private readonly Dictionary<int, MonoFrame> frames = [];
    private readonly Dictionary<int, Value> values = [];
    private readonly Dictionary<int, ThreadMirror> threads = [];
    private readonly Dictionary<int, PendingBreakpoint> breakpoints = [];
    private readonly Dictionary<int, MethodBreakpoint> methodBreakpoints = [];
    private readonly List<Mono.Cecil.AssemblyDefinition> metadataReaders = [];
    private readonly Dictionary<string, string[]> sourceCandidates = new(StringComparer.OrdinalIgnoreCase);
    private VirtualMachine? vm;
    private CancellationTokenSource? eventsCancellation;
    private StepEventRequest? stepping;
    private ExceptionEventRequest? exceptions;
    private TypeLoadEventRequest? typeLoads;
    private string sourceRoot = "";
    private int nextFrame, nextValue, nextThread, nextBreakpoint;
    private long generation;
    private DebugExceptionRequest exceptionPolicy = new();
    public DebugState State { get; private set; } = new("Detached", Backend: "Mono");

    public async Task<OperationResult> AttachAsync(DebugAttachRequest request)
    {
        lock (gate)
        {
            if (vm != null) throw new InvalidOperationException("Detach the current Mono session first.");
            SetState("Attaching", "Connecting to Mono debugger agent", request.ProcessId);
        }
        Socket? socket = null;
        VirtualMachine? connected = null;
        try
        {
            using var process = Process.GetProcessById(request.ProcessId);
            if (request.StartTimeUtcTicks is { } ticks && process.StartTime.ToUniversalTime().Ticks != ticks)
                throw new InvalidOperationException("The selected process has exited and its PID has been reused.");
            var endpoint = MonoDebuggerEndpoint.Parse(request.MonoEndpoint);
            if (!ListenerBelongsTo(endpoint, request.ProcessId))
                throw new InvalidOperationException($"PID {request.ProcessId} is not listening at {endpoint}. Enable its Mono debug agent before attaching.");
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                SendTimeout = 10000,
                ReceiveTimeout = 10000
            };
            var connection = VirtualMachineManager.ConnectInternalAsync(socket, null!, endpoint, null!);
            connected = await connection.WaitAsync(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
            // The receiver waits for asynchronous events indefinitely while a game runs.
            socket.ReceiveTimeout = 0;
            lock (gate)
            {
                vm = connected;
                sourceRoot = request.SourceRoot;
                vm.Suspend();
                vm.EnableEvents([EventType.AssemblyLoad, EventType.AssemblyUnload, EventType.ThreadStart, EventType.ThreadDeath, EventType.UserBreak], SuspendPolicy.All);
                typeLoads = vm.CreateTypeLoadRequest();
                typeLoads.Enable();
                ConfigureExceptions();
                SetState("Stopped", "Attached to Mono debugger agent", request.ProcessId);
                eventsCancellation = new CancellationTokenSource();
                _ = Task.Run(() => ReadEvents(connected, eventsCancellation.Token));
            }
            return new(true, $"Attached to Mono agent at {endpoint}. Source lines require matching symbols loaded by the target.");
        }
        catch
        {
            try { connected?.Detach(); } catch { try { connected?.ForceDisconnect(); } catch { } }
            socket?.Dispose();
            lock (gate) { vm = null; SetState("Detached", "Mono attach failed"); }
            throw;
        }
    }

    public async Task<OperationResult> LaunchAsync(DebugLaunchRequest request)
    {
        // Unity players need an already-enabled debug agent (development build or separately prepared Doorstop).
        var endpoint = MonoDebuggerEndpoint.Parse(request.MonoEndpoint);
        using var process = Process.Start(new ProcessStartInfo(request.ExecutablePath, request.Arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? Path.GetDirectoryName(request.ExecutablePath)! : request.WorkingDirectory
        }) ?? throw new InvalidOperationException("Unable to launch the Mono target.");
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (process.HasExited) throw new InvalidOperationException("The target exited before its Mono debug agent became available.");
            if (ListenerBelongsTo(endpoint, process.Id))
                return await AttachAsync(new(process.Id, process.StartTime.ToUniversalTime().Ticks, request.SourceRoot, DebuggerBackend.Mono, request.MonoEndpoint)).ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"Launched PID {process.Id}, but no Mono debug agent appeared at {endpoint}. Enable Script Debugging or use a supported prepared Mono game, then attach. The process is still running.");
    }

    public OperationResult Detach()
    {
        lock (gate)
        {
            eventsCancellation?.Cancel();
            eventsCancellation?.Dispose();
            eventsCancellation = null;
            var target = vm;
            vm = null;
            try
            {
                // VM Dispose clears debugger requests and resumes the target as part of the Mono protocol.
                target?.Detach();
            }
            catch (VMDisconnectedException) { }
            catch { try { target?.ForceDisconnect(); } catch { } throw; }
            finally
            {
                frames.Clear(); values.Clear(); threads.Clear(); breakpoints.Clear(); sourceCandidates.Clear();
                methodBreakpoints.Clear();
                foreach (var metadata in metadataReaders) metadata.Dispose();
                metadataReaders.Clear();
                stepping = null; exceptions = null; typeLoads = null;
                SetState("Detached", "Detached");
            }
            return new(true, "Detached; the target continues running.");
        }
    }

    public OperationResult Pause()
    {
        lock (gate)
        {
            var target = RequireConnected();
            if (State.Status == "Stopped") return new(true, "Already paused.");
            target.Suspend();
            SetState("Stopped", "Pause requested", State.ProcessId);
            return new(true);
        }
    }

    public OperationResult Continue()
    {
        lock (gate)
        {
            RequirePaused();
            stepping?.Disable(); stepping = null;
            vm!.Resume();
            InvalidateReferences();
            SetState("Running", "Continued", State.ProcessId);
            return new(true);
        }
    }

    public OperationResult Step(DebugStepRequest request)
    {
        lock (gate)
        {
            RequirePaused();
            var thread = request.ThreadId is { } id ? FindThread(id) : State.ThreadId is { } active ? FindThread(active) : vm!.GetThreads().First();
            var depth = request.Kind.ToLowerInvariant() switch
            {
                "into" => StepDepth.Into,
                "over" => StepDepth.Over,
                "out" => StepDepth.Out,
                _ => throw new ArgumentException("Step kind must be into, over, or out.")
            };
            stepping?.Disable();
            stepping = vm!.CreateStepRequest(thread);
            stepping.Depth = depth;
            stepping.Size = StepSize.Line;
            stepping.Filter = StepFilter.StaticCtor | StepFilter.DebuggerHidden;
            stepping.Enable();
            vm.Resume();
            InvalidateReferences();
            SetState("Running", "Stepping " + request.Kind, State.ProcessId, ThreadId(thread));
            return new(true);
        }
    }

    public DebugBreakpoint SetBreakpoint(DebugBreakpointRequest request)
    {
        lock (gate)
        {
            RequireConnected();
            if (request.Line < 1) throw new ArgumentOutOfRangeException(nameof(request.Line));
            var path = Path.GetFullPath(request.SourcePath);
            if (!File.Exists(path)) throw new FileNotFoundException("Source file does not exist.", path);
            var item = new PendingBreakpoint(++nextBreakpoint, request with { SourcePath = path });
            breakpoints.Add(item.Id, item);
            if (!request.Enabled) return new(item.Id, path, request.Line, false, "Disabled");
            Bind(item);
            return new(item.Id, path, request.Line, item.Requests.Count > 0, item.Message);
        }
    }

    public OperationResult RemoveBreakpoint(int id)
    {
        lock (gate)
        {
            if (methodBreakpoints.TryGetValue(id, out var method))
            {
                method.Request?.Disable();
                methodBreakpoints.Remove(id);
                return new(true);
            }
            if (!breakpoints.TryGetValue(id, out var item)) return new(false, "Breakpoint not found.");
            foreach (var request in item.Requests) request.Disable();
            breakpoints.Remove(id);
            return new(true);
        }
    }

    public IReadOnlyList<DebugBreakpoint> Breakpoints()
    {
        lock (gate)
            return breakpoints.Values.Select(bp => new DebugBreakpoint(bp.Id, bp.Definition.SourcePath, bp.Definition.Line,
                    bp.Requests.Any(r => r.Enabled), bp.Definition.Enabled ? bp.Message : "Disabled"))
                .Concat(methodBreakpoints.Values.Select(bp => bp.Info with { Bound = bp.Request?.Enabled == true }))
                .OrderBy(bp => bp.Id).ToArray();
    }

    public IReadOnlyList<DebugMethod> Methods(DebugMethodsRequest request)
    {
        lock (gate)
        {
            var assembly = FindAssembly(request.ModulePath);
            var metadata = GetMetadata(assembly);
            return AllTypes(metadata.MainModule.Types).SelectMany(type => type.Methods)
                .Where(method => string.IsNullOrWhiteSpace(request.Filter) || method.FullName.Contains(request.Filter, StringComparison.OrdinalIgnoreCase))
                .Skip(Math.Max(0, request.Start)).Take(Math.Clamp(request.Count, 1, 2000))
                .Select(method => new DebugMethod(assembly.Location, method.MetadataToken.ToInt32(), method.FullName, method.HasBody)).ToArray();
        }
    }

    public DebugBreakpoint SetMethodBreakpoint(DebugMethodBreakpointRequest request)
    {
        lock (gate)
        {
            if ((request.MethodToken & unchecked((int)0xff000000)) != 0x06000000 || request.IlOffset < 0)
                throw new ArgumentException("Specify a MethodDef token (0x06...) and a nonnegative IL offset.");
            var assembly = FindAssembly(request.ModulePath);
            var definition = GetMetadata(assembly).MainModule.LookupToken(request.MethodToken) as Mono.Cecil.MethodDefinition
                ?? throw new ArgumentException("The selected module contains no method with that token.");
            if (!definition.HasBody) throw new InvalidOperationException("This method has no managed body to place a breakpoint in.");
            // Name lookup works with older Unity protocols that predate Assembly.GetMethod(token).
            var type = assembly.GetType(definition.DeclaringType.FullName.Replace('/', '+'))
                ?? throw new InvalidOperationException("The declaring type is not available in the Mono runtime.");
            var method = type.GetMethods().FirstOrDefault(candidate => candidate.MetadataToken == request.MethodToken)
                ?? throw new InvalidOperationException("The method is not available in the loaded Mono type.");
            var offset = request.IlOffset;
            var id = ++nextBreakpoint;
            BreakpointEventRequest? native = null;
            DebugBreakpoint info;
            try
            {
                var locations = method.Locations;
                if (offset == 0 && locations.Count > 0 && locations.All(location => location.ILOffset != 0))
                    offset = locations.Min(location => location.ILOffset);
                var body = method.GetMethodBody().GetILAsByteArray();
                if (offset >= body.Length) throw new ArgumentException("The IL offset is outside this method's body.");
                native = vm!.CreateBreakpointRequest(method, offset);
                native.Enable();
                info = new(id, assembly.Location, 0, true,
                    $"Method 0x{request.MethodToken:X8}, IL 0x{offset:X}: {method.FullName}" + (offset != request.IlOffset ? " (first available executable location)" : ""));
            }
            catch (Exception ex) when (ex is ArgumentException or CommandException or NotSupportedException or AbsentInformationException)
            {
                info = new(id, assembly.Location, 0, false, $"Method 0x{request.MethodToken:X8}, IL 0x{offset:X}: Mono agent could not bind this location: {ex.Message}");
                native = null;
            }
            methodBreakpoints.Add(id, new(info, native));
            return info;
        }
    }

    public IReadOnlyList<DebugThread> Threads()
    {
        lock (gate)
            return RequireConnected().GetThreads().Select(t => new DebugThread(ThreadId(t), t.Name ?? $"Thread {t.ThreadId}", State.Status == "Stopped" ? "Stopped" : t.ThreadState.ToString())).ToArray();
    }

    public IReadOnlyList<DebugFrame> Stack(DebugStackRequest request)
    {
        lock (gate)
        {
            RequirePaused();
            var result = new List<DebugFrame>();
            foreach (var frame in FindThread(request.ThreadId).GetFrames().Skip(Math.Max(0, request.StartFrame)).Take(Math.Clamp(request.Count, 1, 1000)))
            {
                var id = ++nextFrame; frames[id] = frame;
                var location = frame.Location;
                var source = location == null ? null : ResolveSource(location.SourceFile);
                var checksum = source == null ? null : CheckSource(source, location?.SourceFileHash).Checksum;
                result.Add(new(id, request.ThreadId, frame.Method.FullName, frame.Method.DeclaringType.Assembly.Location,
                    frame.Method.MetadataToken, frame.ILOffset, source, frame.LineNumber > 0 ? frame.LineNumber : null,
                    checksum != null, checksum));
            }
            return result;
        }
    }

    public IReadOnlyList<DebugValue> Locals(int frameId)
    {
        lock (gate)
        {
            var frame = FindFrame(frameId);
            var result = new List<DebugValue>();
            if (!frame.Method.IsStatic) result.Add(SafeValue("this", () => frame.GetThis()));
            try
            {
                foreach (var variable in frame.GetVisibleVariables()) result.Add(SafeValue(variable.Name, () => frame.GetValue(variable)));
            }
            catch (AbsentInformationException)
            {
                foreach (var parameter in frame.Method.GetParameters()) result.Add(SafeValue(parameter.Name, () => frame.GetValue(parameter)));
                result.Add(new("<locals>", "", "Local-variable names are unavailable; matching symbols are required.", Available: false));
            }
            return result;
        }
    }

    public DebugValue Evaluate(DebugEvaluateRequest request)
    {
        lock (gate)
        {
            var frame = FindFrame(request.FrameId);
            var expression = request.Expression.Trim();
            if (!Regex.IsMatch(expression, @"^(?:this|[A-Za-z_][A-Za-z0-9_]*)(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\d+\])*$", RegexOptions.CultureInvariant))
                throw new ArgumentException("Watch expressions support local/argument names, this, fields and numeric array indexes. Calls and properties are not evaluated.");
            var parts = Regex.Matches(expression, @"[A-Za-z_][A-Za-z0-9_]*|\[\d+\]");
            Value value;
            var name = parts[0].Value;
            if (name == "this") value = frame.GetThis();
            else
            {
                LocalVariable? local = null;
                try { local = frame.GetVisibleVariables().FirstOrDefault(v => v.Name == name); } catch (AbsentInformationException) { }
                if (local != null) value = frame.GetValue(local);
                else
                {
                    var parameter = frame.Method.GetParameters().FirstOrDefault(p => p.Name == name);
                    if (parameter != null) value = frame.GetValue(parameter);
                    else if (!frame.Method.IsStatic) value = ReadField(frame.GetThis(), name);
                    else
                    {
                        var field = AllFields(frame.Method.DeclaringType).FirstOrDefault(f => f.Name == name && f.IsStatic)
                            ?? throw new ArgumentException($"No local, argument or field named '{name}'.");
                        value = field.DeclaringType.GetValue(field, frame.Thread);
                    }
                }
            }
            foreach (Match part in parts.Cast<Match>().Skip(1))
            {
                if (part.Value[0] == '[')
                {
                    if (value is not ArrayMirror array) throw new ArgumentException("Array index applied to a non-array value.");
                    var index = int.Parse(part.Value.AsSpan(1, part.Value.Length - 2), CultureInfo.InvariantCulture);
                    if ((uint)index >= array.Length) throw new IndexOutOfRangeException();
                    value = array[index];
                }
                else value = ReadField(value, part.Value);
            }
            return FormatValue(expression, value);
        }
    }

    public IReadOnlyList<DebugValue> Children(DebugChildrenRequest request)
    {
        lock (gate)
        {
            RequirePaused();
            if (!values.TryGetValue(request.Reference, out var value)) throw new InvalidOperationException("Value reference expired; refresh values after each stop.");
            int start = Math.Max(0, request.Start), count = Math.Clamp(request.Count, 1, 1000);
            if (value is ArrayMirror array)
            {
                if (start >= array.Length) return [];
                var page = array.GetValues(start, Math.Min(count, array.Length - start));
                return page.Select((child, i) => SafeValue($"[{start + i}]", () => child)).ToArray();
            }
            var fields = InstanceFields(value).Skip(start).Take(count).ToArray();
            if (fields.Length == 0) return [];
            if (value is StructMirror structure)
                return fields.Select((field, i) => SafeValue(field.Name, () => structure.Fields[start + i])).ToArray();

            var obj = (ObjectMirror)value;
            try
            {
                var page = obj.GetValues(fields);
                return fields.Select((field, i) => SafeValue(field.Name, () => page[i])).ToArray();
            }
            catch (ArgumentException)
            {
                // An older agent may reject a field. Keep independently readable siblings.
                return fields.Select(field => SafeValue(field.Name, () => obj.GetValue(field))).ToArray();
            }
        }
    }

    public IReadOnlyList<DebugModule> Modules()
    {
        lock (gate)
            return RequireConnected().RootDomain.GetAssemblies().Select(a => new DebugModule(a.Location, a.GetName().Name ?? "", SymbolStatus(a), 0, "Mono")).ToArray();
    }

    private static string SymbolStatus(AssemblyMirror assembly)
    {
        try { return assembly.HasDebugInfo ? "Symbols provided by Mono" : "No symbols provided by Mono"; }
        catch (NotSupportedException) { return "Symbol status unavailable in this Mono protocol version"; }
    }

    private AssemblyMirror FindAssembly(string path) => RequireConnected().RootDomain.GetAssemblies()
        .FirstOrDefault(assembly => string.Equals(assembly.Location, path, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("The selected assembly is no longer loaded; refresh the module list.");

    private Mono.Cecil.AssemblyDefinition GetMetadata(AssemblyMirror assembly)
    {
        if (assembly.Metadata is { } existing) return existing;
        Mono.Cecil.AssemblyDefinition metadata;
        if (File.Exists(assembly.Location))
        {
            metadata = Mono.Cecil.AssemblyDefinition.ReadAssembly(assembly.Location, new Mono.Cecil.ReaderParameters { InMemory = true, ReadingMode = Mono.Cecil.ReadingMode.Immediate });
            try { assembly.Metadata = metadata; } // Upstream validates module name and MVID against the target.
            catch { metadata.Dispose(); throw; }
        }
        else
        {
            try { metadata = assembly.GetMetadata(); }
            catch (NotSupportedException ex) { throw new NotSupportedException("This Mono version cannot provide in-memory metadata. A matching local assembly is required for method browsing.", ex); }
        }
        metadataReaders.Add(metadata);
        return metadata;
    }

    private static IEnumerable<Mono.Cecil.TypeDefinition> AllTypes(IEnumerable<Mono.Cecil.TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in AllTypes(type.NestedTypes)) yield return nested;
        }
    }

    public OperationResult Exceptions(DebugExceptionRequest request)
    {
        lock (gate) { exceptionPolicy = request; if (vm != null) ConfigureExceptions(); return new(true); }
    }

    public void Dispose() { try { Detach(); } catch { } }

    private void ReadEvents(VirtualMachine target, CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var set = target.GetNextEventSet(500);
                if (set == null) continue;
                lock (gate)
                {
                    if (!ReferenceEquals(vm, target)) return;
                    if (set.Events.Any(e => e is VMDeathEvent or VMDisconnectEvent))
                    {
                        vm = null; InvalidateReferences(); SetState("Exited", "Mono target disconnected", State.ProcessId); return;
                    }
                    foreach (var loaded in set.Events.OfType<TypeLoadEvent>())
                        foreach (var bp in breakpoints.Values.Where(b => b.Definition.Enabled)) Bind(bp, loaded.Type);
                    var stop = set.Events.FirstOrDefault(e => e is BreakpointEvent or StepEvent or ExceptionEvent or UserBreakEvent);
                    if (stop != null)
                    {
                        stepping?.Disable(); stepping = null;
                        if (State.Status == "Stopped" && set.SuspendPolicy != SuspendPolicy.None)
                            target.Resume(); // Balance this event's suspension without releasing the existing pause.
                        var reason = stop is ExceptionEvent exception ? $"Exception: {exception.Exception.Type.FullName}" : stop.EventType.ToString();
                        SetState("Stopped", reason, State.ProcessId, stop.Thread == null ? null : ThreadId(stop.Thread));
                    }
                    else if (set.SuspendPolicy != SuspendPolicy.None) target.Resume();
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (!cancellation.IsCancellationRequested && ReferenceEquals(vm, target))
                {
                    try { target.Detach(); } catch { try { target.ForceDisconnect(); } catch { } }
                    vm = null; InvalidateReferences(); SetState("Detached", "Mono connection ended: " + ex.Message, State.ProcessId);
                }
            }
        }
    }

    private void Bind(PendingBreakpoint item, TypeMirror? loadedType = null)
    {
        if (!item.Definition.Enabled) return;
        var types = loadedType != null ? [loadedType] : vm!.GetTypesForSourceFile(Path.GetFileName(item.Definition.SourcePath), true).ToArray();
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods())
            {
                IList<Location> locations;
                try { locations = method.Locations; } catch (AbsentInformationException) { continue; }
                foreach (var location in locations.Where(l => l.LineNumber == item.Definition.Line && Path.GetFileName(l.SourceFile).Equals(Path.GetFileName(item.Definition.SourcePath), StringComparison.OrdinalIgnoreCase)))
                {
                    if (item.Locations.Contains((method.GetId(), location.ILOffset))) continue;
                    var sourceMatch = CheckSource(item.Definition.SourcePath, location.SourceFileHash).Match;
                    if (sourceMatch == SourceMatch.Mismatch) { item.Message = "Source checksum differs from the loaded symbols; breakpoint not bound."; continue; }
                    if (sourceMatch == SourceMatch.Unknown && !string.Equals(ResolveSource(location.SourceFile), item.Definition.SourcePath, StringComparison.OrdinalIgnoreCase))
                    { item.Message = "Source has no checksum and its path cannot be mapped uniquely; breakpoint not bound."; continue; }
                    var bp = vm!.CreateBreakpointRequest(location);
                    bp.Enable();
                    item.Locations.Add((method.GetId(), location.ILOffset)); item.Requests.Add(bp);
                    item.Message = sourceMatch == SourceMatch.Verified ? "Bound; source checksum verified." : "Bound; this Mono runtime did not supply a source checksum.";
                }
            }
        }
    }

    private DebugValue SafeValue(string name, Func<Value> read)
    {
        try { return FormatValue(name, read()); }
        catch (Exception ex) { return new(name, "", ex.Message, Available: false); }
    }

    private DebugValue FormatValue(string name, Value? value)
    {
        if (value == null || value is PrimitiveValue { Value: null }) return new(name, "", "null");
        if (value is PrimitiveValue primitive) return new(name, primitive.Value.GetType().FullName ?? "", Convert.ToString(primitive.Value, CultureInfo.InvariantCulture) ?? "null");
        if (value is StringMirror text) return new(name, "System.String", "\"" + new string(text.GetChars(0, Math.Min(text.Length, 2048))) + (text.Length > 2048 ? "…" : "") + "\"");
        var type = value switch { ObjectMirror obj => obj.Type, StructMirror structure => structure.Type, _ => null };
        if (type == null) return new(name, value.GetType().Name, value.ToString() ?? "");
        int childCount = value is ArrayMirror array ? array.Length : InstanceFields(value).Count();
        int reference = childCount > 0 ? ++nextValue : 0;
        if (reference != 0) values[reference] = value;
        return new(name, type.FullName, value is ArrayMirror a ? $"{type.FullName} [{a.Length}]" : "{" + type.FullName + "}", reference, childCount);
    }

    private static Value ReadField(Value value, string name)
    {
        var type = value switch { ObjectMirror obj => obj.Type, StructMirror structure => structure.Type, _ => throw new ArgumentException("Value has no fields.") };
        var field = AllFields(type).FirstOrDefault(f => f.Name == name && !f.IsStatic) ?? throw new ArgumentException($"No instance field named '{name}'. Properties are not invoked.");
        return value is ObjectMirror objectValue ? objectValue.GetValue(field) : ((StructMirror)value)[name];
    }

    private static IEnumerable<FieldInfoMirror> AllFields(TypeMirror type)
    {
        for (var current = type; current != null; current = current.BaseType)
            foreach (var field in current.GetFields()) yield return field;
    }

    private static IEnumerable<FieldInfoMirror> InstanceFields(Value value) => value switch
    {
        // StructMirror.Fields uses the declared type's nonstatic metadata order.
        StructMirror structure => structure.Type.GetFields().Where(f => !f.IsStatic),
        ObjectMirror obj => AllFields(obj.Type).Where(f => !f.IsStatic),
        _ => []
    };

    private void ConfigureExceptions()
    {
        exceptions?.Disable(); exceptions = null;
        if (exceptionPolicy.BreakOnThrown || exceptionPolicy.BreakOnUnhandled)
        {
            exceptions = vm!.CreateExceptionRequest(null!, exceptionPolicy.BreakOnThrown, exceptionPolicy.BreakOnUnhandled);
            exceptions.Enable();
        }
    }

    private string? ResolveSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (File.Exists(path)) return Path.GetFullPath(path);
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot)) return null;
        var fileName = Path.GetFileName(path);
        if (!sourceCandidates.TryGetValue(fileName, out var candidates))
        {
            candidates = Directory.EnumerateFiles(sourceRoot, fileName, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Take(5000).ToArray();
            sourceCandidates[fileName] = candidates;
        }
        if (candidates.Length == 1) return candidates[0];
        var normalized = path.Replace('\\', '/');
        var ordered = candidates.Select(c => (Path: c, Score: CommonSuffix(c.Replace('\\', '/'), normalized))).OrderByDescending(c => c.Score).ToArray();
        return ordered.Length > 0 && (ordered.Length == 1 || ordered[0].Score > ordered[1].Score) ? ordered[0].Path : null;
    }

    private static int CommonSuffix(string a, string b) { int n = 0; while (n < Math.Min(a.Length, b.Length) && char.ToUpperInvariant(a[^(n + 1)]) == char.ToUpperInvariant(b[^(n + 1)])) n++; return n; }
    internal enum SourceMatch { Verified, Unknown, Mismatch }
    internal static (SourceMatch Match, string? Checksum) CheckSource(string path, byte[]? expected)
    {
        if (!File.Exists(path)) return (SourceMatch.Mismatch, null);
        if (expected == null || expected.Length == 0 || expected.All(b => b == 0)) return (SourceMatch.Unknown, null);
        try
        {
            using var stream = File.OpenRead(path);
            // Some Unity Mono agents expose a Roslyn Portable PDB blob in their fixed
            // 16-byte field: digest length followed by the first 15 digest bytes.
            if (expected.Length == 16 && expected[0] is 20 or 32)
            {
                byte[] full = expected[0] == 20 ? SHA1.HashData(stream) : SHA256.HashData(stream);
                if (full.AsSpan(0, 15).SequenceEqual(expected.AsSpan(1)))
                    return (SourceMatch.Verified, Convert.ToHexString(full));
                stream.Position = 0; // A genuine MD5 digest may start with the same byte.
            }
            var actual = expected.Length switch { 16 => MD5.HashData(stream), 20 => SHA1.HashData(stream), 32 => SHA256.HashData(stream), _ => null };
            if (actual == null) return (SourceMatch.Unknown, null);
            return actual.AsSpan().SequenceEqual(expected) ? (SourceMatch.Verified, Convert.ToHexString(actual)) : (SourceMatch.Mismatch, null);
        }
        catch (IOException) { return (SourceMatch.Mismatch, null); }
        catch (UnauthorizedAccessException) { return (SourceMatch.Mismatch, null); }
    }

    private VirtualMachine RequireConnected() => vm ?? throw new InvalidOperationException("No Mono debugger is attached.");
    private void RequirePaused() { RequireConnected(); if (State.Status != "Stopped") throw new InvalidOperationException("Pause the target before inspecting values or stepping."); }
    private MonoFrame FindFrame(int id) { RequirePaused(); return frames.TryGetValue(id, out var frame) ? frame : throw new InvalidOperationException("Frame reference expired; request the stack again."); }
    private ThreadMirror FindThread(int id) { RequireConnected(); return threads.TryGetValue(id, out var thread) ? thread : throw new ArgumentException("Unknown thread; refresh the thread list."); }
    private int ThreadId(ThreadMirror thread) { foreach (var pair in threads) if (pair.Value.Id == thread.Id) return pair.Key; threads[++nextThread] = thread; return nextThread; }
    private void InvalidateReferences() { frames.Clear(); values.Clear(); }
    private void SetState(string status, string reason, int? processId = null, int? threadId = null)
    {
        if (status == "Stopped") { InvalidateReferences(); generation++; }
        State = new(status, processId, reason, threadId, "Mono", generation);
        changed(State);
    }

    internal static bool ListenerBelongsTo(IPEndPoint endpoint, int processId)
    {
        const int ipv4 = 2, ownerPidListeners = 3, insufficientBuffer = 122;
        byte[] table = [];
        int size = 0, error;
        while ((error = GetExtendedTcpTable(table, ref size, false, ipv4, ownerPidListeners, 0)) == insufficientBuffer)
            table = new byte[size];
        if (error != 0) throw new System.ComponentModel.Win32Exception(error);
        int address = BitConverter.ToInt32(endpoint.Address.GetAddressBytes());
        int count = BitConverter.ToInt32(table);
        bool owned = false;
        for (int i = 0; i < count; i++)
        {
            // MIB_TCPROW_OWNER_PID stores IPv4 bytes and the port in network order.
            int row = sizeof(int) + i * 24;
            int localAddress = BitConverter.ToInt32(table, row + 4);
            int localPort = (table[row + 8] << 8) | table[row + 9];
            if (localPort != endpoint.Port || localAddress != 0 && localAddress != address) continue;
            if (BitConverter.ToInt32(table, row + 20) != processId) return false;
            owned = true;
        }
        return owned;
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable([Out] byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);

    private sealed class PendingBreakpoint(int id, DebugBreakpointRequest definition)
    {
        public int Id { get; } = id;
        public DebugBreakpointRequest Definition { get; } = definition;
        public List<BreakpointEventRequest> Requests { get; } = [];
        public HashSet<(long Method, int Offset)> Locations { get; } = [];
        public string Message { get; set; } = "Pending: no matching loaded method and source line yet.";
    }

    private sealed record MethodBreakpoint(DebugBreakpoint Info, BreakpointEventRequest? Request);
}
