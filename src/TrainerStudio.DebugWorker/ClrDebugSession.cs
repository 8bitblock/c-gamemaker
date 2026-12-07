using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ClrDebug;
using TrainerStudio.Core;

namespace TrainerStudio.DebugWorker;

internal sealed class ClrDebugSession(Action<DebugState> changed) : IDebugSession
{
    private readonly object sync = new();
    private readonly Dictionary<string, (CorDebugModule Module, ModuleSymbols? Symbols)> modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (DebugBreakpoint Info, List<CorDebugFunctionBreakpoint> Handles)> breakpoints = [];
    private readonly Dictionary<int, DebugMethodBreakpointRequest> methodBreakpoints = [];
    private readonly Dictionary<int, CorDebugILFrame> frames = [];
    private readonly Dictionary<int, CorDebugValue> values = [];
    private CorDebug? debugger;
    private CorDebugProcess? process;
    private CorDebugManagedCallback? callback;
    private DbgShim? shim;
    private CorDebugStepper? stepper;
    private int nextReference, nextBreakpoint;
    private string sourceRoot = "";
    private DebugExceptionRequest exceptionSettings = new();
    private volatile DebugState state = new("Detached");
    public DebugState State => state;

    public Task<OperationResult> AttachAsync(DebugAttachRequest request) => Task.Run(() =>
    {
        EnsureDetached();
        using var target = Process.GetProcessById(request.ProcessId);
        if (request.StartTimeUtcTicks is { } ticks && target.StartTime.ToUniversalTime().Ticks != ticks)
            throw new InvalidOperationException("The process has restarted. Select its current process entry.");
        VerifyArchitecture(target);
        sourceRoot = request.SourceRoot;
        string? coreclr = target.Modules.Cast<ProcessModule>().FirstOrDefault(m => m.ModuleName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase))?.FileName;
        if (coreclr is not null)
        {
            var s = GetShim();
            var version = s.CreateVersionStringFromModule(target.Id, coreclr);
            debugger = s.CreateDebuggingInterfaceFromVersionEx(CorDebugInterfaceVersion.CorDebugVersion_4_0, version);
            debugger.Initialize();
        }
        else
        {
            if (!target.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.Equals("clr.dll", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("No CoreCLR or .NET Framework 4 runtime is loaded. For Unity Mono, select the Mono backend and enable its debugger agent.");
            debugger = CreateFrameworkDebugger();
        }
        ConfigureCallbacks();
        state = new("Running", target.Id, "Attached", Backend: coreclr is null ? ".NET Framework" : "CoreCLR");
        try { process = debugger.DebugActiveProcess(target.Id, false); changed(state); }
        catch { Cleanup(); throw; }
        return new OperationResult(true, "Debugger attached.");
    });

    public Task<OperationResult> LaunchAsync(DebugLaunchRequest request) => Task.Run(() =>
    {
        EnsureDetached();
        if (!File.Exists(request.ExecutablePath)) throw new FileNotFoundException("Application executable was not found.", request.ExecutablePath);
        sourceRoot = request.SourceRoot;
        // Framework CreateProcess attaches before managed entry; CoreCLR uses its startup handshake.
        bool modern = File.Exists(System.IO.Path.ChangeExtension(request.ExecutablePath, ".runtimeconfig.json")) ||
            System.IO.Path.GetFileName(request.ExecutablePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);
        if (!modern)
        {
            debugger = CreateFrameworkDebugger();
            ConfigureCallbacks();
            state = new("Running", Reason: "Launching", Backend: ".NET Framework");
            process = debugger.CreateProcess(Quote(request.ExecutablePath) + " " + request.Arguments,
                lpCurrentDirectory: string.IsNullOrWhiteSpace(request.WorkingDirectory) ? System.IO.Path.GetDirectoryName(request.ExecutablePath) : request.WorkingDirectory);
            state = state with { ProcessId = process.Id };
            changed(state);
            return new OperationResult(true, "Application launched under debugger.");
        }
        var s = GetShim();
        var launched = s.CreateProcessForLaunch(Quote(request.ExecutablePath) + " " + request.Arguments, true, IntPtr.Zero,
            string.IsNullOrWhiteSpace(request.WorkingDirectory) ? System.IO.Path.GetDirectoryName(request.ExecutablePath) : request.WorkingDirectory);
        IntPtr startup = IntPtr.Zero;
        try
        {
            using (var target = Process.GetProcessById(launched.ProcessId)) VerifyArchitecture(target);
            startup = s.GetStartupNotificationEvent(launched.ProcessId);
            s.ResumeProcess(launched.ResumeHandle);
            if (WaitForSingleObject(startup, 15000) != 0) throw new TimeoutException("Application did not initialize CoreCLR within 15 seconds.");
            var runtimes = s.EnumerateCLRs(launched.ProcessId);
            try
            {
                var runtime = runtimes.Items.First();
                var version = s.CreateVersionStringFromModule(launched.ProcessId, runtime.Path);
                debugger = s.CreateDebuggingInterfaceFromVersionEx(CorDebugInterfaceVersion.CorDebugVersion_4_0, version);
                debugger.Initialize();
                ConfigureCallbacks();
                state = new("Running", launched.ProcessId, "Launched", Backend: "CoreCLR");
                process = debugger.DebugActiveProcess(launched.ProcessId, false);
                changed(state);
                SetEvent(runtime.Handle);
            }
            finally
            {
                foreach (var runtime in runtimes.Items) SetEvent(runtime.Handle);
                s.CloseCLREnumeration(runtimes);
            }
        }
        catch
        {
            try { s.ResumeProcess(launched.ResumeHandle); } catch { }
            // Wake a runtime blocked by the startup handshake even when attaching failed.
            try { var rs = s.EnumerateCLRs(launched.ProcessId); try { foreach (var r in rs.Items) SetEvent(r.Handle); } finally { s.CloseCLREnumeration(rs); } } catch { }
            Cleanup();
            throw;
        }
        finally { if (startup != IntPtr.Zero) CloseHandle(startup); s.CloseResumeHandle(launched.ResumeHandle); }
        return new OperationResult(true, "Application launched under debugger.");
    });

    private static CorDebug CreateFrameworkDebugger()
    {
        // The convenience constructor selects the worker's runtime version (v10 on this host),
        // which is not a Framework runtime. Explicitly select the installed v4 CLR.
        var runtime = new CLRMetaHost().GetRuntime("v4.0.30319");
        var result = new CorDebug(runtime.GetInterface<ICorDebug>(ClrDebug.Extensions.CLSID_CLRDebuggingLegacy));
        result.Initialize();
        return result;
    }
    private DbgShim GetShim()
    {
        if (shim is not null) return shim;
        string rid = Environment.Is64BitProcess ? "win-x64" : "win-x86";
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "dbgshim.dll");
        if (!File.Exists(path)) path = System.IO.Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", "dbgshim.dll");
        if (!File.Exists(path)) throw new FileNotFoundException("Matching dbgshim.dll must be packaged beside the debugger worker.", path);
        // Keep this native library loaded for the worker lifetime; outstanding COM wrappers depend on it.
        return shim = new DbgShim(NativeLibrary.Load(path));
    }
    private void ConfigureCallbacks()
    {
        callback = new CorDebugManagedCallback();
        callback.OnAnyEvent += (_, e) =>
        {
            try
            {
                bool stop = false;
                int? threadId = null;
                string reason = "";
                lock (sync)
                {
                    switch (e)
                    {
                        case CreateProcessCorDebugManagedCallbackEventArgs cp: process = cp.Process; break;
                        case CreateAppDomainCorDebugManagedCallbackEventArgs ad: ad.AppDomain.Attach(); break;
                        case LoadModuleCorDebugManagedCallbackEventArgs lm:
                            LoadModule(lm.Module);
                            break;
                        case UnloadModuleCorDebugManagedCallbackEventArgs um:
                            if (modules.Remove(um.Module.Name, out var removed)) removed.Symbols?.Dispose();
                            break;
                        case BreakpointCorDebugManagedCallbackEventArgs bp: stop = true; threadId = bp.Thread.Id; reason = "Breakpoint"; break;
                        case StepCompleteCorDebugManagedCallbackEventArgs st: stop = true; threadId = st.Thread.Id; reason = "Step complete"; stepper = null; break;
                        case BreakCorDebugManagedCallbackEventArgs br: stop = true; threadId = br.Thread.Id; reason = "Debugger break"; break;
                        case Exception2CorDebugManagedCallbackEventArgs ex:
                            stop = ex.EventType == CorDebugExceptionCallbackType.DEBUG_EXCEPTION_UNHANDLED ? exceptionSettings.BreakOnUnhandled :
                                ex.EventType == CorDebugExceptionCallbackType.DEBUG_EXCEPTION_FIRST_CHANCE && exceptionSettings.BreakOnThrown;
                            threadId = ex.Thread.Id; reason = ex.EventType.ToString(); break;
                        case ExitProcessCorDebugManagedCallbackEventArgs:
                            process = null; ClearReferences(); SetState("Exited", "Process exited"); return;
                        case DebuggerErrorCorDebugManagedCallbackEventArgs er:
                            SetState("Error", $"CLR debugging error: {er.ErrorHR}"); break;
                    }
                    if (stop) { ClearReferences(); SetState("Stopped", reason, threadId); }
                }
                if (!stop) e.Controller.Continue(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Debugger callback: " + ex.Message);
                try { e.Controller.Continue(false); } catch { }
            }
        };
        debugger!.SetManagedHandler(callback);
    }
    private void LoadModule(CorDebugModule module)
    {
        string path = module.Name;
        ModuleSymbols? symbols = null;
        if (File.Exists(path))
        {
            try { symbols = new ModuleSymbols(path, sourceRoot); }
            catch (Exception ex) { Console.Error.WriteLine($"Symbols for {path}: {ex.Message}"); }
        }
        modules[path] = (module, symbols);
        foreach (var id in breakpoints.Keys.ToArray()) BindBreakpoint(id);
    }
    public OperationResult Pause()
    {
        var p = process ?? throw new InvalidOperationException("No debugger target is attached.");
        if (state.Status == "Stopped") return new(true, "Already paused.");
        p.Stop(5000);
        lock (sync) { ClearReferences(); SetState("Stopped", "Paused"); }
        return new(true);
    }
    public OperationResult Continue()
    {
        lock (sync)
        {
            RequireStopped();
            ClearReferences();
            SetState("Running", "Continued");
            process!.Continue(false);
        }
        return new(true);
    }
    public OperationResult Step(DebugStepRequest request)
    {
        lock (sync)
        {
            RequireStopped();
            string kind = request.Kind?.ToLowerInvariant() ?? "";
            if (kind is not ("in" or "into" or "over" or "out")) throw new ArgumentException("Step kind must be into, over, or out.");
            var threads = process!.Threads;
            var thread = threads.FirstOrDefault(t => t.Id == (request.ThreadId ?? state.ThreadId));
            if (thread is null && request.ThreadId.HasValue) throw new ArgumentException("The selected thread has exited. Refresh the thread list.");
            thread ??= threads.First();
            var frame = thread.ActiveFrame as CorDebugILFrame;
            stepper?.Deactivate();
            stepper = frame?.CreateStepper() ?? thread.CreateStepper();
            stepper.SetUnmappedStopMask(CorDebugUnmappedStop.STOP_NONE);
            stepper.SetRangeIL(true);
            if (kind == "out") stepper.StepOut();
            else
            {
                bool into = kind is "into" or "in";
                var range = frame is null ? null : Symbols(frame)?.StepRange(frame.FunctionToken, frame.IP.pnOffset);
                if (range is { } r) stepper.StepRange(into, [new COR_DEBUG_STEP_RANGE { startOffset = r.Start, endOffset = r.End }], 1);
                else stepper.Step(into);
            }
            ClearReferences(); SetState("Running", "Stepping"); process.Continue(false);
        }
        return new(true);
    }
    public DebugBreakpoint SetBreakpoint(DebugBreakpointRequest request)
    {
        if (request.Line < 1) throw new ArgumentOutOfRangeException(nameof(request.Line));
        // Binding requires a synchronized runtime. Pause briefly if it is currently running.
        bool resume = state.Status == "Running";
        if (resume) Pause();
        try
        {
            lock (sync)
            {
                int id = ++nextBreakpoint;
                breakpoints[id] = (new(id, System.IO.Path.GetFullPath(request.SourcePath), request.Line, false, request.Enabled ? "Pending matching module and verified source" : "Disabled"), []);
                if (request.Enabled) BindBreakpoint(id);
                return breakpoints[id].Info;
            }
        }
        finally { if (resume && state.Status == "Stopped") Continue(); }
    }
    private void BindBreakpoint(int id)
    {
        var entry = breakpoints[id];
        if (entry.Info.Message == "Disabled") return;
        if (entry.Handles.Count > 0) return;
        var bindings = new List<CorDebugFunctionBreakpoint>();
        string message = "Pending matching module and checksum-verified source";
        if (methodBreakpoints.TryGetValue(id, out var methodRequest))
        {
            if (modules.TryGetValue(methodRequest.ModulePath, out var module))
            {
                try
                {
                    var method = module.Symbols?.Method(methodRequest.MethodToken);
                    if (method?.Body is null) throw new ArgumentException("Method does not have an IL body.");
                    if (!method.Body.Instructions.Any(i => i.Offset == methodRequest.IlOffset)) throw new ArgumentException("IL offset is not an instruction boundary in this method.");
                    var bp = module.Module.GetFunctionFromToken(methodRequest.MethodToken).ILCode.CreateBreakpoint(methodRequest.IlOffset);
                    bp.Activate(true); bindings.Add(bp);
                    message = $"Method 0x{methodRequest.MethodToken:X8} at IL_{methodRequest.IlOffset:X4}";
                }
                catch (Exception ex) { message = ex.Message; }
            }
            else message = "Pending method module";
            breakpoints[id] = (entry.Info with { Bound = bindings.Count > 0, Message = message }, bindings);
            return;
        }
        foreach (var pair in modules.Values)
        {
            if (pair.Symbols is null) continue;
            try
            {
                foreach (var point in pair.Symbols.Find(entry.Info.SourcePath, entry.Info.Line))
                {
                    var function = pair.Module.GetFunctionFromToken(point.Token);
                    var bp = function.ILCode.CreateBreakpoint(point.Offset);
                    bp.Activate(true);
                    bindings.Add(bp);
                }
            }
            catch (Exception ex) { message = ex.Message; }
        }
        breakpoints[id] = (entry.Info with { Bound = bindings.Count > 0, Message = bindings.Count > 0 ? $"Bound at {bindings.Count} IL location(s)" : message }, bindings);
    }
    public OperationResult RemoveBreakpoint(int id)
    {
        bool resume = state.Status == "Running";
        if (resume) Pause();
        try { lock (sync) { methodBreakpoints.Remove(id); if (breakpoints.Remove(id, out var bp)) foreach (var handle in bp.Handles) handle.Activate(false); } }
        finally { if (resume && state.Status == "Stopped") Continue(); }
        return new(true);
    }
    public IReadOnlyList<DebugBreakpoint> Breakpoints() { lock (sync) return breakpoints.Values.Select(b => b.Info).ToArray(); }
    public IReadOnlyList<DebugMethod> Methods(DebugMethodsRequest request)
    {
        lock (sync)
        {
            if (!modules.TryGetValue(request.ModulePath, out var module) || module.Symbols is null) throw new ArgumentException("Module metadata is not available.");
            return module.Symbols.Methods.Where(m => m.FullName.Contains(request.Filter, StringComparison.OrdinalIgnoreCase))
                .Skip(Math.Max(0, request.Start)).Take(Math.Clamp(request.Count, 1, 1000))
                .Select(m => new DebugMethod(request.ModulePath, (int)m.MDToken.Raw, m.FullName, m.HasBody)).ToArray();
        }
    }
    public DebugBreakpoint SetMethodBreakpoint(DebugMethodBreakpointRequest request)
    {
        if (request.IlOffset < 0) throw new ArgumentOutOfRangeException(nameof(request.IlOffset));
        bool resume = state.Status == "Running";
        if (resume) Pause();
        try
        {
            lock (sync)
            {
                int id = ++nextBreakpoint;
                methodBreakpoints[id] = request;
                breakpoints[id] = (new(id, request.ModulePath, 0, false, "Pending method module"), []);
                BindBreakpoint(id);
                return breakpoints[id].Info;
            }
        }
        finally { if (resume && state.Status == "Stopped") Continue(); }
    }
    public IReadOnlyList<DebugThread> Threads()
    {
        lock (sync) { RequireStopped(); return process!.Threads.Select(t => new DebugThread(t.Id, $"Thread {t.Id}", t.UserState.ToString())).ToArray(); }
    }
    public IReadOnlyList<DebugFrame> Stack(DebugStackRequest request)
    {
        lock (sync)
        {
            RequireStopped();
            var thread = process!.Threads.First(t => t.Id == request.ThreadId);
            var result = new List<DebugFrame>();
            var documents = new Dictionary<SymbolDocument, (string Path, bool Verified)>();
            foreach (var frame in thread.Chains.SelectMany(c => c.Frames).OfType<CorDebugILFrame>().Skip(Math.Max(0, request.StartFrame)).Take(Math.Clamp(request.Count, 1, 500)))
            {
                int id = ++nextReference, token = frame.FunctionToken, offset = frame.IP.pnOffset;
                frames[id] = frame;
                var symbols = Symbols(frame);
                var point = symbols?.At(token, offset);
                (string Path, bool Verified) source = default;
                if (point is not null && !documents.TryGetValue(point.Document, out source))
                    documents[point.Document] = source = symbols!.Resolve(point.Document);
                result.Add(new(id, thread.Id, symbols?.MethodName(token) ?? $"method 0x{token:X8}", frame.Function.Module.Name, token, offset,
                    point is null ? null : source.Path, point?.Line, source.Verified, source.Verified ? Convert.ToHexString(point!.Document.Hash) : null));
            }
            return result;
        }
    }
    private ModuleSymbols? Symbols(CorDebugILFrame frame) => modules.GetValueOrDefault(frame.Function.Module.Name).Symbols;
    private CorDebugILFrame Frame(int id) { RequireStopped(); return frames.GetValueOrDefault(id) ?? throw new InvalidOperationException("Frame expired; refresh the stack after each stop."); }
    private IEnumerable<(string Name, CorDebugValue Value)> FrameValues(CorDebugILFrame frame)
    {
        var symbols = Symbols(frame);
        var method = symbols?.Method(frame.FunctionToken);
        int argumentCount = method?.Parameters.Count ?? frame.Arguments.Length;
        for (int i = 0; i < argumentCount; i++)
        {
            CorDebugValue? value = null;
            try { value = frame.GetArgument(i); } catch { }
            if (value is not null) yield return (method?.Parameters.ElementAtOrDefault(i)?.Name is { Length: > 0 } n ? n : (i == 0 && method?.HasThis == true ? "this" : $"arg{i}"), value);
        }
        var names = symbols?.LocalNames(frame.FunctionToken, frame.IP.pnOffset);
        int count = method?.Body?.Variables.Count ?? 0;
        for (int i = 0; i < count; i++)
        {
            CorDebugValue? value = null;
            try { value = frame.GetLocalVariable(i); } catch { }
            if (value is not null) yield return (names?.GetValueOrDefault(i) ?? $"local{i}", value);
        }
    }
    public IReadOnlyList<DebugValue> Locals(int frameId)
    {
        lock (sync)
        {
            var frame = Frame(frameId);
            var result = FrameValues(frame).Select(p => Render(p.Name, p.Value)).ToList();
            var names = Symbols(frame)?.LocalNames(frame.FunctionToken, frame.IP.pnOffset);
            if (names is not null) foreach (var name in names.Values.Distinct()) if (!result.Any(v => v.Name == name)) result.Add(new(name, "", "Unavailable (optimized away or outside scope)", Available: false));
            return result;
        }
    }
    public DebugValue Evaluate(DebugEvaluateRequest request)
    {
        lock (sync)
        {
            var frame = Frame(request.FrameId);
            var expression = request.Expression.Trim();
            if (!Regex.IsMatch(expression, @"^[A-Za-z_][\w]*(?:\.[A-Za-z_]\w*|\[\d+\])*$"))
                throw new ArgumentException("Watches support local/argument names, instance fields, and numeric array indices (for example player.Health or items[0]). Method calls and arbitrary expressions are not executed.");
            var parts = Regex.Matches(expression, @"[A-Za-z_]\w*|\[\d+\]").Select(m => m.Value).ToArray();
            CorDebugValue? value = FrameValues(frame).FirstOrDefault(p => p.Name == parts[0]).Value;
            if (value is null) return new(expression, "", "Name is not available in this frame", Available: false);
            foreach (var part in parts.Skip(1))
            {
                value = Dereference(value);
                if (part.StartsWith('[') && value is CorDebugArrayValue array) value = array.GetElementAtPosition(int.Parse(part[1..^1], CultureInfo.InvariantCulture));
                else if (value is CorDebugObjectValue obj)
                {
                    var field = ObjectFields(obj).FirstOrDefault(p => p.Field.Name.String == part);
                    if (field.Field is null) throw new InvalidOperationException($"Field '{part}' was not found.");
                    value = obj.GetFieldValue(field.Owner.Raw, (int)field.Field.MDToken.Raw);
                }
                else throw new InvalidOperationException($"Field '{part}' was not found.");
            }
            return Render(expression, value);
        }
    }
    public IReadOnlyList<DebugValue> Children(DebugChildrenRequest request)
    {
        lock (sync)
        {
            RequireStopped();
            if (!values.TryGetValue(request.Reference, out var value)) throw new InvalidOperationException("Value expired; inspect it again after stopping.");
            value = Dereference(value);
            int start = Math.Max(0, request.Start), count = Math.Clamp(request.Count, 1, 500);
            if (value is CorDebugArrayValue array)
                return Enumerable.Range(start, Math.Max(0, Math.Min(count, array.Count - start))).Select(i => ReadChild($"[{i}]", () => array.GetElementAtPosition(i))).ToArray();
            if (value is not CorDebugObjectValue obj) return [];
            return ObjectFields(obj).Skip(start).Take(count).Select(p => ReadChild(p.Field.Name.String,
                () => obj.GetFieldValue(p.Owner.Raw, (int)p.Field.MDToken.Raw))).ToArray();
        }
    }
    private DebugValue ReadChild(string name, Func<CorDebugValue> read)
    {
        try { return Render(name, read()); }
        catch (Exception ex) { return new(name, "", ex.Message, Available: false); }
    }
    private IEnumerable<(CorDebugClass Owner, dnlib.DotNet.FieldDef Field)> ObjectFields(CorDebugObjectValue obj)
    {
        CorDebugType? type = obj.ExactType;
        for (int depth = 0; type is not null && depth < 20; depth++)
        {
            var klass = type.Class;
            var definition = modules.GetValueOrDefault(klass.Module.Name).Symbols?.Type(klass.Token);
            if (definition is not null)
            foreach (var field in definition.Fields.Where(f => !f.IsStatic))
                yield return (klass, field);
            try { type = type.Base; } catch { break; }
        }
    }
    private static CorDebugValue Dereference(CorDebugValue value)
    {
        for (int depth = 0; value is CorDebugReferenceValue reference && !reference.IsNull && depth < 5; depth++) value = reference.Dereference();
        if (value is CorDebugBoxValue box) return box.Object;
        return value;
    }
    private DebugValue Render(string name, CorDebugValue raw)
    {
        try
        {
            if (raw is CorDebugReferenceValue reference && reference.IsNull) return new(name, raw.Type.ToString(), "null");
            var value = Dereference(raw);
            string type = value.Type.ToString().Replace("ELEMENT_TYPE_", "");
            if (value is CorDebugStringValue str) return new(name, "string", System.Text.Json.JsonSerializer.Serialize(str.GetString(Math.Min(str.Length + 1, 4097))));
            if (value is CorDebugGenericValue generic && value is not CorDebugObjectValue)
            {
                IntPtr ptr = Marshal.AllocHGlobal(Math.Max(value.Size, 8));
                try
                {
                    generic.GetValue(ptr);
                    object formatted = value.Type switch
                    {
                        CorElementType.Boolean => Marshal.ReadByte(ptr) != 0,
                        CorElementType.Char => (char)Marshal.ReadInt16(ptr),
                        CorElementType.I1 => (sbyte)Marshal.ReadByte(ptr),
                        CorElementType.U1 => Marshal.ReadByte(ptr),
                        CorElementType.I2 => Marshal.ReadInt16(ptr),
                        CorElementType.U2 => (ushort)Marshal.ReadInt16(ptr),
                        CorElementType.I4 => Marshal.ReadInt32(ptr),
                        CorElementType.U4 => (uint)Marshal.ReadInt32(ptr),
                        CorElementType.I8 => Marshal.ReadInt64(ptr),
                        CorElementType.U8 => (ulong)Marshal.ReadInt64(ptr),
                        CorElementType.R4 => Marshal.PtrToStructure<float>(ptr),
                        CorElementType.R8 => Marshal.PtrToStructure<double>(ptr),
                        _ => $"0x{Marshal.ReadIntPtr(ptr):X}"
                    };
                    return new(name, type, Convert.ToString(formatted, CultureInfo.InvariantCulture) ?? "");
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            int children = value is CorDebugArrayValue arr ? arr.Count : value is CorDebugObjectValue instance ? ObjectFields(instance).Count() : 0;
            if (value is CorDebugObjectValue obj)
                type = modules.GetValueOrDefault(obj.Class.Module.Name).Symbols?.Type(obj.Class.Token)?.FullName ?? type;
            int id = children > 0 ? ++nextReference : 0;
            if (id != 0) values[id] = raw;
            return new(name, type, value is CorDebugArrayValue ? $"{type}[{children}]" : $"{{{type}}}", id, children);
        }
        catch (Exception ex) { return new(name, "", ex.Message, Available: false); }
    }
    public IReadOnlyList<DebugModule> Modules()
    {
        lock (sync) return modules.Select(p => new DebugModule(p.Key, System.IO.Path.GetFileName(p.Key), p.Value.Symbols?.Status ?? "No metadata", p.Value.Symbols?.MethodCount ?? 0, state.Backend)).ToArray();
    }
    public OperationResult Exceptions(DebugExceptionRequest request) { lock (sync) exceptionSettings = request; return new(true); }
    public OperationResult Detach()
    {
        if (process is not null)
        {
            if (state.Status != "Stopped") Pause();
            lock (sync)
            {
                stepper?.Deactivate(); stepper = null;
                foreach (var bp in breakpoints.Values) foreach (var handle in bp.Handles) try { handle.Activate(false); } catch { }
                process.Detach();
                process = null;
            }
        }
        Cleanup();
        state = new("Detached", Reason: "Detached; target continues running", Generation: state.Generation + 1); changed(state);
        return new(true);
    }
    private void Cleanup()
    {
        lock (sync)
        {
            foreach (var module in modules.Values) module.Symbols?.Dispose();
            modules.Clear(); breakpoints.Clear(); methodBreakpoints.Clear(); ClearReferences();
            try { debugger?.Terminate(); } catch { }
            debugger = null; callback = null;
        }
    }
    private void ClearReferences() { frames.Clear(); values.Clear(); }
    private void RequireStopped() { if (process is null || state.Status != "Stopped") throw new InvalidOperationException("Pause the target before inspecting managed state."); }
    private void EnsureDetached() { if (process is not null) throw new InvalidOperationException("Detach from the current target first."); }
    private void SetState(string status, string reason, int? threadId = null)
    {
        state = state with { Status = status, Reason = reason, ThreadId = threadId, Generation = state.Generation + 1 };
        changed(state);
    }
    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
    private static void VerifyArchitecture(Process target)
    {
        if (!IsWow64Process2(target.Handle, out var processMachine, out var nativeMachine)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        bool x86 = processMachine == 0x14c || (processMachine == 0 && nativeMachine == 0x14c);
        if (x86 == Environment.Is64BitProcess) throw new InvalidOperationException($"Target requires the {(x86 ? "x86" : "x64")} debugger worker.");
    }
    public void Dispose() { try { Detach(); } catch (Exception ex) { Console.Error.WriteLine("Detach on shutdown: " + ex.Message); try { process?.Continue(false); } catch { } } }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

