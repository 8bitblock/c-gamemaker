using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mono.Debugger.Soft;
using MonoFrame = Mono.Debugger.Soft.StackFrame;

namespace TrainerStudio.SemanticBridge;

/// <summary>Mono protocol mirrors only. Native Rust owns endpoint authorization, sessions and expression traversal.</summary>
internal sealed class DebugMonoBridge(Action<object> emit) : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<int, MonoFrame> frames = [];
    private readonly Dictionary<int, Value> values = [];
    private readonly Dictionary<int, ThreadMirror> threads = [];
    private readonly Dictionary<int, FieldInfoMirror> fields = [];
    private readonly Dictionary<int, BreakpointEventRequest> breakpoints = [];
    private VirtualMachine? vm; private CancellationTokenSource? cancellation; private StepEventRequest? stepping; private ExceptionEventRequest? exceptions;
    private int next; private bool suspended;
    private VirtualMachine Target => vm ?? throw new InvalidOperationException("No Mono debugger target.");
    public object? Invoke(string method, JsonElement p)
    {
        if (method == "debug.raw.attach")
        {
            var endpoint = IPEndPoint.Parse(p.GetProperty("endpoint").GetString()!);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { SendTimeout = 10000, ReceiveTimeout = 10000 };
            try { vm = VirtualMachineManager.ConnectInternalAsync(socket, null!, endpoint, null!).WaitAsync(TimeSpan.FromSeconds(12)).GetAwaiter().GetResult(); socket.ReceiveTimeout = 0; vm.Suspend(); suspended = true; vm.EnableEvents([EventType.AssemblyLoad, EventType.AssemblyUnload, EventType.ThreadStart, EventType.ThreadDeath, EventType.UserBreak], SuspendPolicy.All); var types = vm.CreateTypeLoadRequest(); types.Enable(); cancellation = new(); var target = vm; _ = Task.Run(() => Events(target, cancellation.Token)); return null; }
            catch { socket.Dispose(); Dispose(); throw; }
        }
        if (method == "debug.raw.detach") { Dispose(); return null; }
        lock (gate)
        {
            switch (method)
            {
                case "debug.raw.pause": if (!suspended) { Target.Suspend(); suspended = true; } return null;
                case "debug.raw.continue": stepping?.Disable(); stepping = null; Target.Resume(); suspended = false; return null;
                case "debug.raw.step":
                    stepping?.Disable(); stepping = Target.CreateStepRequest(threads[p.GetProperty("threadId").GetInt32()]);
                    stepping.Depth = p.GetProperty("kind").GetString() switch { "out" => StepDepth.Out, "over" => StepDepth.Over, _ => StepDepth.Into };
                    stepping.Size = StepSize.Line; stepping.Filter = StepFilter.StaticCtor | StepFilter.DebuggerHidden; stepping.Enable(); Target.Resume(); suspended = false; return null;
                case "debug.raw.exceptions":
                    exceptions?.Disable(); exceptions = null; bool thrown = p.GetProperty("breakOnThrown").GetBoolean(), unhandled = p.GetProperty("breakOnUnhandled").GetBoolean();
                    if (thrown || unhandled) { exceptions = Target.CreateExceptionRequest(null!, thrown, unhandled); exceptions.Enable(); } return null;
                case "debug.raw.handles.clear": frames.Clear(); values.Clear(); fields.Clear(); return null;
                case "debug.raw.threads": return Target.GetThreads().Select(thread => new { id = ThreadId(thread), name = thread.Name ?? "Thread " + thread.ThreadId, state = thread.ThreadState.ToString() }).ToArray();
                case "debug.raw.modules": return Target.RootDomain.GetAssemblies().Select(assembly => new { path = assembly.Location }).ToArray();
                case "debug.raw.source.methods":
                    return Target.GetTypesForSourceFile(p.GetProperty("fileName").GetString()!, true).SelectMany(type => type.GetMethods()).Select(method =>
                    {
                        object[] locations;
                        try { locations = method.Locations.Select(location => (object)new { offset = location.ILOffset, line = location.LineNumber, sourcePath = location.SourceFile, checksum = location.SourceFileHash is { } hash ? Convert.ToHexString(hash) : null }).ToArray(); }
                        catch (AbsentInformationException) { locations = []; }
                        return new { module = method.DeclaringType.Assembly.Location, declaringType = method.DeclaringType.FullName, methodToken = method.MetadataToken, locations };
                    }).ToArray();
                case "debug.raw.stack":
                    return threads[p.GetProperty("threadId").GetInt32()].GetFrames().Skip(p.GetProperty("start").GetInt32()).Take(p.GetProperty("count").GetInt32()).Select(frame => { int id = ++next; frames[id] = frame; var location = frame.Location; return new { handle = id, module = frame.Method.DeclaringType.Assembly.Location, methodToken = frame.Method.MetadataToken, method = frame.Method.FullName, ilOffset = frame.ILOffset, sourcePath = location?.SourceFile, line = frame.LineNumber, sourceChecksum = location?.SourceFileHash is { } hash ? Convert.ToHexString(hash) : null }; }).ToArray();
                case "debug.raw.frame.values":
                    var current = frames[p.GetProperty("handle").GetInt32()]; var named = new List<object>();
                    if (!current.Method.IsStatic) named.Add(Read("this", current.GetThis));
                    try { foreach (var local in current.GetVisibleVariables()) named.Add(Read(local.Name, () => current.GetValue(local))); }
                    catch (AbsentInformationException) { foreach (var parameter in current.Method.GetParameters()) named.Add(Read(parameter.Name, () => current.GetValue(parameter))); named.Add(new { name = "<locals>", error = "Local-variable names are unavailable; matching symbols are required." }); }
                    return new { named };
                case "debug.raw.frame.staticFields":
                    var selected = frames[p.GetProperty("handle").GetInt32()]; return FieldList(selected.Method.DeclaringType, includeBase: true);
                case "debug.raw.value.staticField":
                    var frame = frames[p.GetProperty("frameHandle").GetInt32()]; var field = fields[p.GetProperty("fieldHandle").GetInt32()]; return Keep(field.DeclaringType.GetValue(field, frame.Thread));
                case "debug.raw.value.describe": return Describe(values[p.GetProperty("handle").GetInt32()]);
                case "debug.raw.value.element": return Keep(((ArrayMirror)values[p.GetProperty("handle").GetInt32()])[p.GetProperty("index").GetInt32()]);
                case "debug.raw.value.field":
                    var value = values[p.GetProperty("handle").GetInt32()]; var f = fields[p.GetProperty("fieldHandle").GetInt32()]; return Keep(value is StructMirror structure ? structure[f.Name] : ((ObjectMirror)value).GetValue(f));
                case "debug.raw.breakpoint.add":
                    var assembly = Target.RootDomain.GetAssemblies().First(a => a.Location.Equals(p.GetProperty("module").GetString(), StringComparison.OrdinalIgnoreCase));
                    var type = assembly.GetType(p.GetProperty("declaringType").GetString()!) ?? throw new ArgumentException("The declaring type is not loaded.");
                    var methodMirror = type.GetMethods().First(m => m.MetadataToken == p.GetProperty("methodToken").GetInt32());
                    var bp = Target.CreateBreakpointRequest(methodMirror, p.GetProperty("ilOffset").GetInt32()); bp.Enable(); int bpId = ++next; breakpoints[bpId] = bp; return bpId;
                case "debug.raw.method.locations":
                    var a = Target.RootDomain.GetAssemblies().First(a => a.Location.Equals(p.GetProperty("module").GetString(), StringComparison.OrdinalIgnoreCase));
                    return a.GetType(p.GetProperty("declaringType").GetString()!)!.GetMethods().First(m => m.MetadataToken == p.GetProperty("methodToken").GetInt32()).Locations.Select(location => new { offset = location.ILOffset, line = location.LineNumber, sourcePath = location.SourceFile, checksum = location.SourceFileHash is { } hash ? Convert.ToHexString(hash) : null }).ToArray();
                case "debug.raw.breakpoint.remove": if (breakpoints.Remove(p.GetProperty("id").GetInt32(), out var old)) old.Disable(); return null;
                default: throw new ArgumentException("Unknown Mono debugging primitive: " + method);
            }
        }
    }
    private object Read(string name, Func<Value> read) { try { return new { name, handle = Keep(read()) }; } catch (Exception e) { return new { name, error = e.GetBaseException().Message }; } }
    private int Keep(Value value) { int id = ++next; values[id] = value; return id; }
    private int ThreadId(ThreadMirror thread) { foreach (var pair in threads) if (pair.Value.Id == thread.Id) return pair.Key; int id = ++next; threads[id] = thread; return id; }
    private List<object> FieldList(TypeMirror type, bool includeBase)
    {
        var result = new List<object>(); int depth = 0;
        for (var current = type; current is not null && depth++ < 64; current = includeBase ? current.BaseType : null)
            foreach (var field in current.GetFields()) { int id = ++next; fields[id] = field; result.Add(new { handle = id, name = field.Name, isStatic = field.IsStatic }); }
        return result;
    }
    private object Describe(Value value) => value switch
    {
        PrimitiveValue primitive when primitive.Value is null => new { kind = "null" },
        PrimitiveValue primitive => new { kind = "primitive", value = primitive.Value is char ch ? ch.ToString() : primitive.Value, type = primitive.Value!.GetType().FullName },
        StringMirror text => new { kind = "string", value = new string(text.GetChars(0,Math.Min(text.Length,4096))), length = text.Length },
        ArrayMirror array => new { kind = "array", count = array.Length, type = array.Type.FullName },
        StructMirror structure => new { kind = "object", type = structure.Type.FullName, fields = FieldList(structure.Type, false) },
        ObjectMirror obj => new { kind = "object", type = obj.Type.FullName, fields = FieldList(obj.Type, true) },
        _ => (object)new { kind = "unavailable" }
    };
    private void Events(VirtualMachine target, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var set = target.GetNextEventSet(500); if (set is null) continue;
                lock (gate)
                {
                    if (!ReferenceEquals(vm, target)) return;
                    if (set.Events.Any(e => e is VMDeathEvent or VMDisconnectEvent)) { vm = null; emit(new { kind = "exited" }); return; }
                    foreach (var e in set.Events) if (e is AssemblyLoadEvent or AssemblyUnloadEvent or TypeLoadEvent) emit(new { kind = "modulesChanged" });
                    var stop = set.Events.FirstOrDefault(e => e is BreakpointEvent or StepEvent or ExceptionEvent or UserBreakEvent);
                    if (stop is not null) { stepping?.Disable(); stepping = null; if (suspended && set.SuspendPolicy != SuspendPolicy.None) target.Resume(); suspended = true; emit(new { kind = "stopped", reason = stop.EventType.ToString(), threadId = stop.Thread is null ? (int?)null : ThreadId(stop.Thread) }); }
                    else if (set.SuspendPolicy != SuspendPolicy.None) target.Resume();
                }
            }
        }
        catch (Exception e) { if (!token.IsCancellationRequested) emit(new { kind = "error", message = e.GetBaseException().Message }); }
    }
    public void Dispose()
    {
        cancellation?.Cancel(); cancellation?.Dispose(); cancellation = null; var target = vm; vm = null;
        try { target?.Detach(); } catch { try { target?.ForceDisconnect(); } catch { } }
        lock (gate) { frames.Clear(); values.Clear(); threads.Clear(); fields.Clear(); breakpoints.Clear(); stepping = null; exceptions = null; suspended = false; }
    }
}
