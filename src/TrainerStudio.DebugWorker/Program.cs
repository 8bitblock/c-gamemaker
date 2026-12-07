using TrainerStudio.Core;
using TrainerStudio.DebugWorker;

var host = new WorkerHost();
TrainerStudio.DebugWorker.IDebugSession? session = null;
var commands = new SemaphoreSlim(1, 1);
void Changed(DebugState state) => host.EmitAsync("debug.state", state).GetAwaiter().GetResult();
try
{
    await host.RunAsync(async request =>
    {
        await commands.WaitAsync();
        try
        {
            if (request.Method == "unity.inspect") return UnityDoorstopPreparation.Inspect(request.Read<UnityExecutableRequest>().ExecutablePath);
            if (request.Method == "unity.prepare") return await UnityDoorstopPreparation.PrepareAsync(request.Read<UnityPrepareRequest>());
            if (request.Method == "unity.restore") return UnityDoorstopPreparation.Restore(request.Read<UnityExecutableRequest>().ExecutablePath);
            if (request.Method is "debug.attach" or "debug.launch")
            {
                var backend = request.Method == "debug.attach" ? request.Read<DebugAttachRequest>().Backend : request.Read<DebugLaunchRequest>().Backend;
                if (session?.State.Status is "Running" or "Stopped") throw new InvalidOperationException("Detach before selecting another target.");
                if (backend == DebuggerBackend.Auto)
                    backend = request.Method == "debug.attach" ? RuntimeSelector.ForProcess(request.Read<DebugAttachRequest>().ProcessId) : RuntimeSelector.ForLaunch(request.Read<DebugLaunchRequest>().ExecutablePath);
                session?.Dispose();
                session = backend == DebuggerBackend.Mono ? new MonoDebugSession(Changed) : new ClrDebugSession(Changed);
                try
                {
                    return request.Method == "debug.attach" ? await session.AttachAsync(request.Read<DebugAttachRequest>()) : await session.LaunchAsync(request.Read<DebugLaunchRequest>());
                }
                catch
                {
                    // Failed initialization must not leave a phantom Running session blocking retries.
                    session.Dispose();
                    session = null;
                    throw;
                }
            }
            if (request.Method == "debug.capabilities") return new DebugCapabilities();
            if (request.Method == "debug.state") return session?.State ?? new DebugState("Detached");
            var s = session ?? throw new InvalidOperationException("Attach or launch a debugger target first.");
            return request.Method switch
            {
                "debug.detach" => s.Detach(), "debug.pause" => s.Pause(), "debug.continue" => s.Continue(),
                "debug.step" => s.Step(request.Read<DebugStepRequest>()),
                "debug.breakpoints.set" => s.SetBreakpoint(request.Read<DebugBreakpointRequest>()),
                "debug.breakpoints.list" => s.Breakpoints(),
                "debug.breakpoints.method" => s.SetMethodBreakpoint(request.Read<DebugMethodBreakpointRequest>()),
                "debug.methods" => s.Methods(request.Read<DebugMethodsRequest>()),
                "debug.breakpoints.remove" => s.RemoveBreakpoint(request.Read<DebugRemoveBreakpointRequest>().Id),
                "debug.threads" => s.Threads(), "debug.stack" => s.Stack(request.Read<DebugStackRequest>()),
                "debug.locals" => s.Locals(request.Read<DebugLocalsRequest>().FrameId),
                "debug.evaluate" => s.Evaluate(request.Read<DebugEvaluateRequest>()),
                "debug.children" => s.Children(request.Read<DebugChildrenRequest>()), "debug.modules" => s.Modules(),
                "debug.exceptions" => s.Exceptions(request.Read<DebugExceptionRequest>()),
                _ => throw new ArgumentException("Unknown debugger operation: " + request.Method)
            };
        }
        finally { commands.Release(); }
    });
}
finally { await commands.WaitAsync(); try { session?.Dispose(); } finally { commands.Release(); } }

