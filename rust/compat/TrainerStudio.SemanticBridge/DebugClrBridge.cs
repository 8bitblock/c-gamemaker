using System.Runtime.InteropServices;
using System.Text.Json;
using ClrDebug;

namespace TrainerStudio.SemanticBridge;

/// <summary>Opaque CLR debugging API handles. Native Rust owns sessions, stopped generations, symbols and expressions.</summary>
internal sealed class DebugClrBridge(Action<object> emit) : IDisposable
{
    private readonly object sync = new();
    private readonly Dictionary<string, CorDebugModule> modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, CorDebugILFrame> frames = [];
    private readonly Dictionary<int, CorDebugValue> values = [];
    private readonly Dictionary<int, CorDebugClass> classes = [];
    private readonly Dictionary<int, CorDebugFunctionBreakpoint> breakpoints = [];
    private CorDebug? debugger;
    private CorDebugProcess? process;
    private CorDebugManagedCallback? callback;
    private CorDebugStepper? stepper;
    private DbgShim? shim;
    private int next;
    private bool breakThrown, breakUnhandled = true;
    public object? Invoke(string method, JsonElement p)
    {
        switch (method)
        {
            case "debug.raw.attach":
                int pid = p.GetProperty("processId").GetInt32();
                string core = p.TryGetProperty("runtimeModule", out var runtime) ? runtime.GetString() ?? "" : "";
                debugger = core.Length == 0 ? Framework() : GetShim().CreateDebuggingInterfaceFromVersionEx(CorDebugInterfaceVersion.CorDebugVersion_4_0, GetShim().CreateVersionStringFromModule(pid, core));
                if (core.Length > 0) debugger.Initialize();
                Configure();
                try { process = debugger.DebugActiveProcess(pid, false); return new { processId = pid }; }
                catch { Dispose(); throw; }
            case "debug.raw.launch": return Launch(p);
            case "debug.raw.detach": Dispose(); return null;
            case "debug.raw.pause": Target.Stop(5000); return null;
            case "debug.raw.continue": Target.Continue(false); return null;
            case "debug.raw.step":
                var thread = Target.Threads.First(t => t.Id == p.GetProperty("threadId").GetInt32());
                stepper?.Deactivate(); stepper = thread.ActiveFrame?.CreateStepper() ?? thread.CreateStepper();
                stepper.SetUnmappedStopMask(CorDebugUnmappedStop.STOP_NONE); stepper.SetRangeIL(true);
                string kind = p.GetProperty("kind").GetString()!;
                if (kind == "out") stepper.StepOut();
                else if (p.TryGetProperty("start", out var start) && p.TryGetProperty("end", out var end)) stepper.StepRange(kind is "in" or "into", [new COR_DEBUG_STEP_RANGE { startOffset = start.GetInt32(), endOffset = end.GetInt32() }], 1);
                else stepper.Step(kind is "in" or "into");
                Target.Continue(false); return null;
            case "debug.raw.exceptions": breakThrown = p.GetProperty("breakOnThrown").GetBoolean(); breakUnhandled = p.GetProperty("breakOnUnhandled").GetBoolean(); return null;
            case "debug.raw.handles.clear": lock (sync) { frames.Clear(); values.Clear(); classes.Clear(); } return null;
            case "debug.raw.threads": return Target.Threads.Select(t => new { id = t.Id, name = "Thread " + t.Id, state = t.UserState.ToString() }).ToArray();
            case "debug.raw.modules": lock (sync) return modules.Keys.Select(path => new { path }).ToArray();
            case "debug.raw.stack":
                var selected = Target.Threads.First(t => t.Id == p.GetProperty("threadId").GetInt32());
                return selected.Chains.SelectMany(c => c.Frames).OfType<CorDebugILFrame>().Skip(p.GetProperty("start").GetInt32()).Take(p.GetProperty("count").GetInt32()).Select(frame =>
                {
                    int id; lock (sync) { id = ++next; frames[id] = frame; }
                    return new { handle = id, module = frame.Function.Module.Name, methodToken = (int)frame.FunctionToken, ilOffset = frame.IP.pnOffset };
                }).ToArray();
            case "debug.raw.frame.values":
                CorDebugILFrame current; lock (sync) current = frames[p.GetProperty("handle").GetInt32()];
                return new { arguments = current.Arguments.Select(Keep).ToArray(), locals = current.LocalVariables.Select(Keep).ToArray() };
            case "debug.raw.value.describe": return Describe(Value(p));
            case "debug.raw.value.dereference":
                var reference = Value(p);
                return Keep(reference is CorDebugReferenceValue rv ? rv.Dereference() : reference is CorDebugBoxValue box ? box.Object : reference);
            case "debug.raw.value.field":
                var obj = (CorDebugObjectValue)Value(p); CorDebugClass owner; lock (sync) owner = classes[p.GetProperty("classHandle").GetInt32()];
                return Keep(obj.GetFieldValue(owner.Raw, p.GetProperty("token").GetInt32()));
            case "debug.raw.value.element": return Keep(((CorDebugArrayValue)Value(p)).GetElementAtPosition(p.GetProperty("index").GetInt32()));
            case "debug.raw.breakpoint.add":
                CorDebugModule module; lock (sync) module = modules[p.GetProperty("module").GetString()!];
                var bp = module.GetFunctionFromToken(p.GetProperty("methodToken").GetInt32()).ILCode.CreateBreakpoint(p.GetProperty("ilOffset").GetInt32()); bp.Activate(true);
                lock (sync) { int id = ++next; breakpoints[id] = bp; return id; }
            case "debug.raw.breakpoint.remove": lock (sync) { if (breakpoints.Remove(p.GetProperty("id").GetInt32(), out var old)) old.Activate(false); } return null;
            default: throw new ArgumentException("Unknown CLR debugging primitive: " + method);
        }
    }
    private CorDebugProcess Target => process ?? throw new InvalidOperationException("No CLR debugger target.");
    private CorDebugValue Value(JsonElement p) { lock (sync) return values[p.GetProperty("handle").GetInt32()]; }
    private int Keep(CorDebugValue value) { lock (sync) { int id = ++next; values[id] = value; return id; } }
    private object Describe(CorDebugValue value)
    {
        if (value is CorDebugReferenceValue reference) return new { kind = "reference", isNull = reference.IsNull, elementType = value.Type.ToString() };
        if (value is CorDebugBoxValue) return new { kind = "box" };
        if (value is CorDebugStringValue text) return new { kind = "string", value = text.GetString(Math.Min(text.Length + 1, 4097)), length = text.Length };
        if (value is CorDebugArrayValue array) return new { kind = "array", count = array.Count, elementType = array.ElementType.ToString() };
        if (value is CorDebugGenericValue generic && value is not CorDebugObjectValue)
        {
            int size = Math.Min(value.Size, 65536); var pointer = Marshal.AllocHGlobal(size);
            try { if (value.Size > size) throw new InvalidDataException("CLR primitive payload exceeds the transport bound."); generic.GetValue(pointer); byte[] bytes = new byte[size]; Marshal.Copy(pointer, bytes, 0, size); return new { kind = "scalar", elementType = value.Type.ToString(), bytesBase64 = Convert.ToBase64String(bytes) }; }
            finally { Marshal.FreeHGlobal(pointer); }
        }
        if (value is CorDebugObjectValue obj)
        {
            var owners = new List<object>();
            for (var type = obj.ExactType; type is not null && owners.Count < 64; type = type.Base)
            {
                var owner = type.Class; int id; lock (sync) { id = ++next; classes[id] = owner; }
                owners.Add(new { handle = id, module = owner.Module.Name, token = (int)owner.Token });
            }
            return new { kind = "object", classes = owners };
        }
        return new { kind = "unavailable", elementType = value.Type.ToString() };
    }
    private object Launch(JsonElement p)
    {
        string command = p.GetProperty("commandLine").GetString()!, directory = p.GetProperty("workingDirectory").GetString()!;
        if (!p.GetProperty("modern").GetBoolean()) { debugger = Framework(); Configure(); process = debugger.CreateProcess(command, lpCurrentDirectory: directory); return new { processId = process.Id }; }
        var s = GetShim(); var launched = s.CreateProcessForLaunch(command, true, IntPtr.Zero, directory); IntPtr startup = IntPtr.Zero;
        try
        {
            startup = s.GetStartupNotificationEvent(launched.ProcessId); s.ResumeProcess(launched.ResumeHandle);
            if (WaitForSingleObject(startup, 15000) != 0) throw new TimeoutException("Application did not initialize CoreCLR within 15 seconds.");
            var runtimes = s.EnumerateCLRs(launched.ProcessId);
            try
            {
                var runtime = runtimes.Items.First(); debugger = s.CreateDebuggingInterfaceFromVersionEx(CorDebugInterfaceVersion.CorDebugVersion_4_0, s.CreateVersionStringFromModule(launched.ProcessId, runtime.Path));
                debugger.Initialize(); Configure(); process = debugger.DebugActiveProcess(launched.ProcessId, false);
                return new { processId = launched.ProcessId };
            }
            finally { foreach (var runtime in runtimes.Items) SetEvent(runtime.Handle); s.CloseCLREnumeration(runtimes); }
        }
        catch { try { s.ResumeProcess(launched.ResumeHandle); } catch { } try { var rs = s.EnumerateCLRs(launched.ProcessId); try { foreach (var r in rs.Items) SetEvent(r.Handle); } finally { s.CloseCLREnumeration(rs); } } catch { } Dispose(); throw; }
        finally { if (startup != IntPtr.Zero) CloseHandle(startup); s.CloseResumeHandle(launched.ResumeHandle); }
    }
    private static CorDebug Framework() { var runtime = new CLRMetaHost().GetRuntime("v4.0.30319"); var result = new CorDebug(runtime.GetInterface<ICorDebug>(ClrDebug.Extensions.CLSID_CLRDebuggingLegacy)); result.Initialize(); return result; }
    private DbgShim GetShim() => shim ??= new DbgShim(NativeLibrary.Load(File.Exists(Path.Combine(AppContext.BaseDirectory,"dbgshim.dll")) ? Path.Combine(AppContext.BaseDirectory, "dbgshim.dll") : Path.Combine(AppContext.BaseDirectory,"runtimes",Environment.Is64BitProcess ? "win-x64" : "win-x86","native","dbgshim.dll")));
    private void Configure()
    {
        callback = new CorDebugManagedCallback();
        callback.OnAnyEvent += (_, e) =>
        {
            bool stop = false; int? thread = null; string? reason = null;
            try
            {
                switch (e)
                {
                    case CreateProcessCorDebugManagedCallbackEventArgs cp: process = cp.Process; break;
                    case CreateAppDomainCorDebugManagedCallbackEventArgs ad: ad.AppDomain.Attach(); break;
                    case LoadModuleCorDebugManagedCallbackEventArgs lm: lock (sync) modules[lm.Module.Name] = lm.Module; emit(new { kind = "moduleLoaded", path = lm.Module.Name }); break;
                    case UnloadModuleCorDebugManagedCallbackEventArgs um: lock (sync) modules.Remove(um.Module.Name); emit(new { kind = "moduleUnloaded", path = um.Module.Name }); break;
                    case BreakpointCorDebugManagedCallbackEventArgs bp: stop = true; thread = bp.Thread.Id; reason = "Breakpoint"; break;
                    case StepCompleteCorDebugManagedCallbackEventArgs st: stop = true; thread = st.Thread.Id; reason = "Step complete"; stepper = null; break;
                    case BreakCorDebugManagedCallbackEventArgs br: stop = true; thread = br.Thread.Id; reason = "Debugger break"; break;
                    case Exception2CorDebugManagedCallbackEventArgs ex: stop = ex.EventType == CorDebugExceptionCallbackType.DEBUG_EXCEPTION_UNHANDLED ? breakUnhandled : ex.EventType == CorDebugExceptionCallbackType.DEBUG_EXCEPTION_FIRST_CHANCE && breakThrown; thread = ex.Thread.Id; reason = ex.EventType.ToString(); break;
                    case ExitProcessCorDebugManagedCallbackEventArgs: process = null; emit(new { kind = "exited" }); return;
                    case DebuggerErrorCorDebugManagedCallbackEventArgs error: emit(new { kind = "error", message = error.ErrorHR.ToString() }); break;
                }
                if (stop) emit(new { kind = "stopped", threadId = thread, reason }); else e.Controller.Continue(false);
            }
            catch (Exception error) { emit(new { kind = "error", message = error.GetBaseException().Message }); try { e.Controller.Continue(false); } catch { } }
        };
        debugger!.SetManagedHandler(callback);
    }
    public void Dispose()
    {
        var target = process; process = null;
        if (target is not null) { try { target.Stop(2000); } catch { } lock (sync) { foreach (var bp in breakpoints.Values) { try { bp.Activate(false); } catch { } } } try { target.Detach(); } catch { try { target.Continue(false); } catch { } } }
        lock (sync) { breakpoints.Clear(); frames.Clear(); values.Clear(); classes.Clear(); modules.Clear(); }
        try { debugger?.Terminate(); } catch { } debugger = null; callback = null; stepper = null;
    }
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
