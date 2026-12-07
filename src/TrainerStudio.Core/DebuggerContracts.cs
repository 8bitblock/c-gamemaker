using System.Net;
using System.Net.Sockets;

namespace TrainerStudio.Core;

public static class MonoDebuggerEndpoint
{
    public static IPEndPoint Parse(string? value)
    {
        var endpoint = value?.Trim() ?? "";
        if (endpoint.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase))
            endpoint = "127.0.0.1" + endpoint["localhost".Length..];
        if (endpoint.Length > 256 || !IPEndPoint.TryParse(endpoint, out var parsed) || parsed.Port == 0
            || parsed.AddressFamily != AddressFamily.InterNetwork || !IPAddress.IsLoopback(parsed.Address))
            throw new ArgumentException("Enter a local IPv4 Mono endpoint and port, such as 127.0.0.1:10000.");
        return parsed;
    }
}

public sealed record DebugAttachRequest(int ProcessId, long? StartTimeUtcTicks = null, string SourceRoot = "", DebuggerBackend Backend = DebuggerBackend.Auto, string MonoEndpoint = "127.0.0.1:10000");
public sealed record DebugLaunchRequest(string ExecutablePath, string Arguments = "", string WorkingDirectory = "", string SourceRoot = "", DebuggerBackend Backend = DebuggerBackend.Auto, string MonoEndpoint = "127.0.0.1:10000");
public sealed record DebugStepRequest(string Kind = "over", int? ThreadId = null);
public sealed record DebugBreakpointRequest(string SourcePath, int Line, bool Enabled = true);
public sealed record DebugRemoveBreakpointRequest(int Id);
public sealed record DebugMethodsRequest(string ModulePath, string Filter = "", int Start = 0, int Count = 200);
public sealed record DebugMethod(string ModulePath, int Token, string Name, bool HasBody);
public sealed record DebugMethodBreakpointRequest(string ModulePath, int MethodToken, int IlOffset = 0);
public sealed record DebugStackRequest(int ThreadId, int StartFrame = 0, int Count = 100);
public sealed record DebugLocalsRequest(int FrameId);
public sealed record DebugEvaluateRequest(int FrameId, string Expression);
public sealed record DebugChildrenRequest(int Reference, int Start = 0, int Count = 100);
public sealed record DebugExceptionRequest(bool BreakOnThrown = false, bool BreakOnUnhandled = true);
public sealed record DebugState(string Status, int? ProcessId = null, string Reason = "", int? ThreadId = null, string Backend = "", long Generation = 0);
public sealed record DebugThread(int Id, string Name, string State);
public sealed record DebugFrame(int Id, int ThreadId, string Method, string Module, int MethodToken, int IlOffset, string? SourcePath = null, int? Line = null, bool SourceVerified = false, string? SourceChecksum = null);
public sealed record DebugValue(string Name, string Type, string Value, int Reference = 0, int ChildCount = 0, bool Available = true);
public sealed record DebugModule(string Path, string Name, string SymbolStatus, int MethodCount, string Runtime);
public sealed record DebugBreakpoint(int Id, string SourcePath, int Line, bool Bound, string Message = "");

/// <summary>Values and frame references are valid only during their current stopped generation.</summary>
public sealed record DebugCapabilities(bool SourceBreakpoints = true, bool Stepping = true, bool Locals = true, bool MemberWatches = true, bool FunctionEvaluation = false, bool EditAndContinue = false);

public sealed record UnityExecutableRequest(string ExecutablePath);
public sealed record UnityPrepareRequest(string ExecutablePath, string ExpectedUnityVersion, string PackageZipPath = "", int Port = 10000, bool WaitForDebugger = false);
public sealed record UnityPreparationInfo(string ExecutablePath, string UnityVersion, string Architecture, string? MonoRuntimePath, bool IsPrepared, bool CanPrepare, string Message);
