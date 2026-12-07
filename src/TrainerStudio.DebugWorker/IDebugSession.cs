using TrainerStudio.Core;

namespace TrainerStudio.DebugWorker;

internal interface IDebugSession : IDisposable
{
    DebugState State { get; }
    Task<OperationResult> AttachAsync(DebugAttachRequest request);
    Task<OperationResult> LaunchAsync(DebugLaunchRequest request);
    OperationResult Detach();
    OperationResult Pause();
    OperationResult Continue();
    OperationResult Step(DebugStepRequest request);
    DebugBreakpoint SetBreakpoint(DebugBreakpointRequest request);
    DebugBreakpoint SetMethodBreakpoint(DebugMethodBreakpointRequest request);
    IReadOnlyList<DebugBreakpoint> Breakpoints();
    IReadOnlyList<DebugMethod> Methods(DebugMethodsRequest request);
    OperationResult RemoveBreakpoint(int id);
    IReadOnlyList<DebugThread> Threads();
    IReadOnlyList<DebugFrame> Stack(DebugStackRequest request);
    IReadOnlyList<DebugValue> Locals(int frameId);
    DebugValue Evaluate(DebugEvaluateRequest request);
    IReadOnlyList<DebugValue> Children(DebugChildrenRequest request);
    IReadOnlyList<DebugModule> Modules();
    OperationResult Exceptions(DebugExceptionRequest request);
}
