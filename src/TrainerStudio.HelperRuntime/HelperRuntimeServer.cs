using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

/// <summary>Same-user transport; providers execute requests from their game-thread update callbacks.</summary>
public sealed class HelperRuntimeServer : IDisposable
{
    private static readonly JsonSerializerSettings Json = new JsonSerializerSettings
    {
        ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy { ProcessDictionaryKeys = false }
        }, MaxDepth = 64,
        TypeNameHandling = TypeNameHandling.None, Formatting = Formatting.None, Converters = { new StringEnumConverter() }
    };
    private readonly ConcurrentQueue<Pending> pending = new ConcurrentQueue<Pending>();
    private readonly ConcurrentQueue<Guid> abandonedLeases = new ConcurrentQueue<Guid>();
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private readonly Dictionary<Guid, Tuple<string, HelperRuntimeWireResponse>> completed = new Dictionary<Guid, Tuple<string, HelperRuntimeWireResponse>>();
    private readonly Queue<Guid> completedOrder = new Queue<Guid>();
    private readonly RuntimeReflectionEngine engine;
    private readonly object engineGate = new object(), registrationGate = new object();
    private readonly int processId;
    private readonly long started;
    private readonly Task server;
    private Stream? activePipe;
#if NET48
    private bool useLegacyPipe;
#endif
    private DateTime nextCleanup;
    private int disposed;
    public Task Completion => server;
    public IReadOnlyList<RuntimeModuleIdentity> Modules { get; private set; }
    public IReadOnlyList<string> BindingIds { get { lock (engineGate) return engine.BindingIds; } }
    public string PipeName => "TrainerStudio.HelperRuntime.v1." + processId + "." + started;

    public HelperRuntimeServer(IEnumerable<RuntimeBindingCatalog> catalogs, Action<RuntimeMemberRequest>? validateGameContext = null, Func<IEnumerable<Assembly>>? assemblies = null,
        IRuntimeMethodHooks? methodHooks = null)
    {
        using (var process = Process.GetCurrentProcess()) { processId = process.Id; started = process.StartTime.ToUniversalTime().Ticks; }
        var snapshot = catalogs.ToArray();
        if (snapshot.Length > RuntimeReflectionEngine.MaximumCatalogs || snapshot.Sum(catalog => (long)catalog.Members.Count) > RuntimeReflectionEngine.MaximumCatalogMemberReferences)
            throw new InvalidDataException("The runtime binding catalogs exceed their count or member limit.");
        Modules = Array.AsReadOnly(snapshot.SelectMany(catalog => catalog.Modules).GroupBy(module => module.RelativePath, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray());
        engine = new RuntimeReflectionEngine(snapshot, assemblies, validateGameContext, methodHooks);
        server = Task.Run(() => RunAsync(lifetime.Token));
    }
    public static HelperRuntimeServer FromDirectory(string bindingDirectory, string gameDirectory, HelperRuntimeKind runtime,
        Action<RuntimeMemberRequest>? validateGameContext = null, Func<IEnumerable<Assembly>>? assemblies = null, IRuntimeMethodHooks? methodHooks = null)
        => new HelperRuntimeServer(LoadBindings(bindingDirectory, gameDirectory, runtime), validateGameContext, assemblies, methodHooks);

    public static IReadOnlyList<RuntimeBindingCatalog> LoadBindings(string bindingDirectory, string gameDirectory, HelperRuntimeKind runtime)
        => LoadBindings(bindingDirectory, gameDirectory, runtime, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Adds new catalogs without replacing the pipe, leases, or existing object handles.</summary>
    public void AddBindingsFromDirectory(string bindingDirectory, string gameDirectory, HelperRuntimeKind runtime)
    {
        lock (registrationGate)
        {
            HashSet<string> known;
            lock (engineGate)
            {
                if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(HelperRuntimeServer));
                known = new HashSet<string>(engine.BindingIds, StringComparer.OrdinalIgnoreCase);
            }
            // File I/O and hashing do not hold the engine gate or interrupt the game's request pump.
            var additions = LoadBindings(bindingDirectory, gameDirectory, runtime, known);
            lock (engineGate)
            {
                if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(HelperRuntimeServer));
                engine.AddCatalogs(additions);
                Modules = Array.AsReadOnly(Modules.Concat(additions.SelectMany(catalog => catalog.Modules))
                    .GroupBy(module => module.RelativePath, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray());
            }
        }
    }

    private static IReadOnlyList<RuntimeBindingCatalog> LoadBindings(string bindingDirectory, string gameDirectory, HelperRuntimeKind runtime, HashSet<string> known)
    {
        if (!Directory.Exists(bindingDirectory)) throw new InvalidOperationException("No helper runtime bindings are installed. Run Runtime setup in Maker.");
        var files = Directory.GetFiles(bindingDirectory, "*.runtime.json", SearchOption.TopDirectoryOnly);
        if (files.Length < 1 || files.Length > RuntimeReflectionEngine.MaximumCatalogs) throw new InvalidDataException("Install between one and 1024 helper runtime bindings.");
        var catalogs = new List<RuntimeBindingCatalog>();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long memberCount = 0;
        foreach (string path in files)
        {
            string fileName = Path.GetFileName(path);
            string namedBinding = fileName.Substring(0, fileName.Length - ".runtime.json".Length);
            if (HelperRuntimeValidation.IsHash(namedBinding) && known.Contains(namedBinding)) continue;
            if (new FileInfo(path).Length > 128 * 1024 * 1024) throw new InvalidDataException("A helper binding exceeds its size limit.");
            var catalog = JsonConvert.DeserializeObject<RuntimeBindingCatalog>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("Empty helper binding.");
            HelperRuntimeValidation.Validate(catalog);
            if (catalog.Runtime != runtime) throw new InvalidDataException("The installed binding targets a different runtime.");
            if (known.Contains(catalog.BindingId)) continue;
            memberCount += catalog.Members.Count;
            if (memberCount > RuntimeReflectionEngine.MaximumCatalogMemberReferences) throw new InvalidDataException("The runtime binding catalogs exceed their member limit.");
            VerifyModules(gameDirectory, catalog, hashes); catalogs.Add(catalog);
        }
        return catalogs;
    }
    public static void VerifyModules(string directory, RuntimeBindingCatalog catalog)
        => VerifyModules(directory, catalog, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    private static void VerifyModules(string directory, RuntimeBindingCatalog catalog, Dictionary<string, string> hashes)
    {
        string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var module in catalog.Modules)
        {
            string path = Path.GetFullPath(Path.Combine(root, module.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A runtime module escapes the game directory.");
            for (string? parent = path; parent is not null && parent.Length >= root.Length - 1; parent = Path.GetDirectoryName(parent))
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Runtime modules cannot traverse filesystem links.");
            if (!hashes.TryGetValue(path, out string? actual))
            {
                using (var input = File.OpenRead(path)) using (var hash = SHA256.Create())
                    actual = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "");
                hashes.Add(path, actual);
            }
            if (!actual.Equals(module.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The installed runtime binding does not match " + module.RelativePath + ". Regenerate and set up the current build.");
        }
    }
    // One operation per update; arbitrary game methods cannot safely be preempted.
    public void Pump()
    {
        lock (engineGate) PumpCore();
    }
    private void PumpCore()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        engine.BindCurrentThread();
        while (abandonedLeases.TryDequeue(out var lease)) engine.AbandonLease(lease);
        if (DateTime.UtcNow >= nextCleanup) { engine.CleanupExpiredHandles(); nextCleanup = DateTime.UtcNow.AddSeconds(10); }
        if (!pending.TryDequeue(out var work)) return;
        RuntimeMemberResult result;
        try
        {
            void Check()
            {
                if (work.Cancelled.IsCancellationRequested || lifetime.IsCancellationRequested || DateTime.UtcNow.Ticks >= work.Wire.DeadlineUtcTicks)
                    throw new OperationCanceledException("The runtime request expired or its client disconnected before execution.");
            }
            Check(); result = engine.Execute(work.Wire.LeaseId, work.Wire.Request, Check);
        }
        catch (Exception error) { result = Failure(error.GetBaseException().Message); }
        // A method may finish after its connection/deadline was lost. Clean up
        // before publishing its result: successful RPC teardown also cancels
        // this token and must not invalidate the script's surviving handles.
        if (work.Cancelled.IsCancellationRequested || DateTime.UtcNow.Ticks >= work.Wire.DeadlineUtcTicks)
            engine.AbandonLease(work.Wire.LeaseId);
        work.Result.TrySetResult(result);
    }
    private async Task RunAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            using (var pipe = CreatePipe())
            {
                activePipe = pipe;
                try
                {
#if NET48
                    if (pipe is LegacyMonoPipe legacy) await legacy.ConnectAsync(cancellation).ConfigureAwait(false);
                    else
                    {
                        try { await ((NamedPipeServerStream)pipe).WaitForConnectionAsync(cancellation).ConfigureAwait(false); }
                        catch (NotImplementedException) { useLegacyPipe = true; continue; }
                    }
#else
                    await ((NamedPipeServerStream)pipe).WaitForConnectionAsync(cancellation).ConfigureAwait(false);
#endif
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(18));
                        string line = await ReadLineAsync(pipe, timeout.Token).ConfigureAwait(false);
                        var wire = JsonConvert.DeserializeObject<HelperRuntimeWireRequest>(line, Json) ?? throw new InvalidDataException("Empty runtime request.");
                        try { ValidateWire(wire); }
                        catch (Exception error) when (error is InvalidDataException || error is ArgumentException)
                        {
                            await WriteResponseAsync(pipe, Reply(wire, Failure(error.GetBaseException().Message)), timeout.Token).ConfigureAwait(false);
                            continue;
                        }
                        HelperRuntimeWireResponse response;
                        if (completed.TryGetValue(wire.RequestId, out var previous))
                        {
                            if (previous.Item1 != line)
                            {
                                await WriteResponseAsync(pipe, Reply(wire, Failure("A runtime request identity was reused with different contents.")), timeout.Token).ConfigureAwait(false);
                                continue;
                            }
                            response = previous.Item2;
                        }
                        else
                        {
                            if (pending.Count >= 32)
                            {
                                await WriteResponseAsync(pipe, Reply(wire, Failure("The game-thread runtime queue is full.")), timeout.Token).ConfigureAwait(false);
                                continue;
                            }
                            using (var interrupted = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
                            {
                                var work = new Pending(wire, interrupted); pending.Enqueue(work);
                                Task disconnect = ObserveDisconnectAsync(pipe, interrupted);
                                bool completedNormally = false, responseWritten = false;
                                try
                                {
                                    TimeSpan remaining = TimeSpan.FromTicks(Math.Max(1, wire.DeadlineUtcTicks - DateTime.UtcNow.Ticks));
                                    var expiry = Task.Delay(remaining, interrupted.Token);
                                    if (await Task.WhenAny(work.Result.Task, expiry).ConfigureAwait(false) != work.Result.Task)
                                    {
                                        interrupted.Cancel();
                                        response = Reply(wire, Failure("The runtime deadline elapsed. An operation that had already started may have completed; do not retry automatically."));
                                    }
                                    else response = Reply(wire, await work.Result.Task.ConfigureAwait(false));
                                    completed[wire.RequestId] = Tuple.Create(line, response); completedOrder.Enqueue(wire.RequestId);
                                    while (completedOrder.Count > 256) completed.Remove(completedOrder.Dequeue());
                                    completedNormally = work.Result.Task.IsCompleted && !interrupted.IsCancellationRequested;
                                    await WriteResponseAsync(pipe, response, timeout.Token).ConfigureAwait(false);
                                    responseWritten = true;
                                }
                                finally
                                {
                                    if (!completedNormally || !responseWritten) abandonedLeases.Enqueue(wire.LeaseId);
                                    interrupted.Cancel(); pipe.Dispose();
                                    try { await disconnect.ConfigureAwait(false); } catch (Exception) { }
                                }
                            }
                            continue;
                        }
                        await WriteResponseAsync(pipe, response, timeout.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException || error is OperationCanceledException || error is ObjectDisposedException || error is ArgumentException || error is InvalidOperationException || error is JsonException)
                { /* A failed transport never retries a game operation. */ }
                finally { if (ReferenceEquals(activePipe, pipe)) activePipe = null; }
            }
        }
    }
    private void ValidateWire(HelperRuntimeWireRequest wire)
    {
        long now = DateTime.UtcNow.Ticks;
        if (wire.Protocol != 1 || wire.RequestId == Guid.Empty || wire.LeaseId == Guid.Empty || wire.ProcessId != processId || wire.ProcessStartTimeUtcTicks != started || wire.DeadlineUtcTicks <= now || wire.DeadlineUtcTicks - now > TimeSpan.FromSeconds(15).Ticks)
            throw new InvalidDataException("The runtime request version, process identity, lease, or deadline is invalid.");
        HelperRuntimeValidation.Validate(wire.Request);
    }
    private static HelperRuntimeWireResponse Reply(HelperRuntimeWireRequest wire, RuntimeMemberResult result) => new HelperRuntimeWireResponse
    { Protocol = 1, RequestId = wire.RequestId, LeaseId = wire.LeaseId, ProcessId = wire.ProcessId, ProcessStartTimeUtcTicks = wire.ProcessStartTimeUtcTicks, Result = result };
    private static RuntimeMemberResult Failure(string message) => new RuntimeMemberResult
    { Success = false, Message = message.Length <= 16000 ? message : message.Substring(0, 16000) };
    private Stream CreatePipe()
    {
#if NET48
        // Unity's Windows Mono implements neither WindowsIdentity.User nor all
        // managed ACL APIs. Build the same current-user-only DACL with Win32.
        IntPtr token = IntPtr.Zero, user = IntPtr.Zero, sidText = IntPtr.Zero, descriptor = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out token)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            GetTokenInformation(token, 1, IntPtr.Zero, 0, out int length);
            if (length <= 0 || length > 65536) throw new InvalidOperationException("The process user token is unavailable.");
            user = Marshal.AllocHGlobal(length);
            if (!GetTokenInformation(token, 1, user, length, out _) || !ConvertSidToStringSid(Marshal.ReadIntPtr(user), out sidText))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            string sid = Marshal.PtrToStringUni(sidText) ?? throw new InvalidOperationException("The process user SID is unavailable.");
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor("D:P(A;;GA;;;" + sid + ")", 1, out descriptor, out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var attributes = new NativeSecurityAttributes { Length = Marshal.SizeOf(typeof(NativeSecurityAttributes)), Descriptor = descriptor };
            IntPtr nativePipe = CreateNamedPipe("\\\\.\\pipe\\" + PipeName, useLegacyPipe ? 0x00080003u : 0x40080003u,
                useLegacyPipe ? 1u : 0u, 1, 4096, 4096, 0, ref attributes);
            if (nativePipe == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            // Older Unity Mono cannot marshal a returned SafePipeHandle. Transfer ownership explicitly.
            var handle = new Microsoft.Win32.SafeHandles.SafePipeHandle(nativePipe, true);
            if (useLegacyPipe) return new LegacyMonoPipe(handle);
            try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally
        {
            if (descriptor != IntPtr.Zero) LocalFree(descriptor);
            if (sidText != IntPtr.Zero) LocalFree(sidText);
            if (user != IntPtr.Zero) Marshal.FreeHGlobal(user);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
#else
        return new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#endif
    }
#if NET48
    [StructLayout(LayoutKind.Sequential)] private struct NativeSecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, int length, out int returnedLength);
    [DllImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateNamedPipe(string name, uint mode, uint pipeMode, uint instances, uint outputBuffer, uint inputBuffer, uint timeout, ref NativeSecurityAttributes attributes);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
#endif
    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellation)
    {
        using (var content = new MemoryStream())
        {
            var buffer = new byte[4096];
            while (true)
            {
                int count = await stream.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("The runtime client disconnected.");
                int newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
                int length = newline < 0 ? count : newline;
                if (content.Length + length > 64 * 1024) throw new InvalidDataException("Runtime requests are limited to 64 KiB.");
                content.Write(buffer, 0, length);
                if (newline < 0) continue;
                if (newline != count - 1) throw new InvalidDataException("A runtime connection accepts one request.");
                return new UTF8Encoding(false, true).GetString(content.GetBuffer(), 0, (int)content.Length);
            }
        }
    }
    private static async Task ObserveDisconnectAsync(Stream stream, CancellationTokenSource interrupted)
    {
        try { var one = new byte[1]; await stream.ReadAsync(one, 0, 1, interrupted.Token).ConfigureAwait(false); interrupted.Cancel(); }
        catch (Exception) { try { interrupted.Cancel(); } catch (ObjectDisposedException) { } }
    }
    private static async Task WriteResponseAsync(Stream stream, HelperRuntimeWireResponse response, CancellationToken cancellation)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(response, Json) + "\n");
        if (bytes.Length > 1024 * 1024) throw new InvalidDataException("The runtime result exceeds 1 MiB.");
        await stream.WriteAsync(bytes, 0, bytes.Length, cancellation).ConfigureAwait(false); await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); activePipe?.Dispose();
        lock (engineGate) engine.ClearPersistentRules();
        while (pending.TryDequeue(out var work)) { try { work.Cancelled.Cancel(); } catch (ObjectDisposedException) { } work.Result.TrySetCanceled(); }
        _ = server.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
    }
    private sealed class Pending
    {
        internal readonly HelperRuntimeWireRequest Wire; internal readonly CancellationTokenSource Cancelled;
        internal readonly TaskCompletionSource<RuntimeMemberResult> Result = new TaskCompletionSource<RuntimeMemberResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Pending(HelperRuntimeWireRequest wire, CancellationTokenSource cancelled) { Wire = wire; Cancelled = cancelled; }
    }
}
