using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.LauncherHost;

internal sealed record DrawingModeRequest(Guid Id, Guid SessionId, string? Mode = null, string? Renderer = null);
internal sealed record DrawingRouteStatus(Guid SessionId, int ProcessId, string Mode, string Backend, string Message, string Renderer);

// Only the game attachment owns the native surface. Menu visibility, each script's complete
// replacement frames, and the lifetime of the desktop fallback are independent of one another.
internal sealed class InternalGraphicsSession(SessionCoordinator session, Func<Guid?> attachedId,
    Func<LauncherGameWindow> readWindow, ScriptDrawingGate gate, Func<string, object?, Task> emit,
    Action<InternalMenuSurface, ProcessEntry, Action>? load = null)
{
    private readonly object sync = new();
    private readonly SemaphoreSlim starts = new(1);
    private InternalMenuSurface? surface;
    private Task? startup;
    private string? startupError;
    private Guid? menuToken, run;
    private ScriptDrawingUpdate? frame, submitted;
    private long deadline, desktopSequence, nextWindowCheck, waitingSince;
    private LauncherGameWindow? gameWindow;
    private Timer? timer;
    private bool desktopVisible, retainDx12Queue;
    private string mode = "auto", renderer = "auto";
    private DrawingRouteStatus? status;

    private bool Attached(Guid? id, Guid sessionId, int pid) =>
        id is not null && id == attachedId() && session.Target?.ProcessId == pid &&
        session.MemoryState is { Attached: true } memory && memory.SessionId == sessionId && memory.ProcessId == pid;

    private static string? Unsupported(ProcessEntry target, MemoryStatus memory) =>
        target.Architecture != "x64" ? "Internal drawing requires a 64-bit game." :
        !memory.CanWrite || memory.WritesPaused ? "Starting the internal renderer requires a writable attachment." : null;

    // Caller holds sync. Every new remote call waits for an earlier startup to finish, even if
    // its attachment was cancelled. A late Start cannot displace a newer session in the game.
    private Task EnsureStarted(Guid id, Guid sessionId, ProcessEntry target, LauncherGameWindow window)
    {
        if (surface is not null) return startup!;
        var next = new InternalMenuSurface(new(id, sessionId), target.ProcessId, window);
        next.SetRenderer(InternalRenderer.Parse(renderer));
        surface = next;
        void Authorize()
        {
            lock (sync)
            {
                if (surface != next || !ReferenceEquals(target, session.Target) || !Attached(id, sessionId, target.ProcessId) ||
                    session.MemoryState is not { CanWrite: true, WritesPaused: false })
                    throw new InvalidOperationException("The internal renderer attachment has ended or become read-only.");
            }
        }
        startup = Task.Run(async () =>
        {
            await starts.WaitAsync().ConfigureAwait(false);
            try
            {
                Authorize();
                if (load is null) next.Start(target, Authorize);
                else load(next, target, Authorize);
                Authorize();
            }
            catch (Exception error)
            {
                lock (sync)
                {
                    if (surface == next)
                    {
                        startupError = error.GetBaseException().Message;
                        CloseSurface();
                    }
                }
                throw;
            }
            finally { starts.Release(); }
        });
        // Automatic script startup doesn't block the authenticated worker event reader.
        // Its error is retained for status and desktop fallback; explicit menu callers await it.
        _ = startup.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        return startup;
    }

    private void CloseSurface()
    {
        surface?.Dispose();
        surface = null;
        startup = null;
        submitted = null;
        retainDx12Queue = false;
    }

    public async Task<object> StartMenuAsync(InternalMenuStart request)
    {
        Task starting;
        Guid token = Guid.NewGuid();
        var window = readWindow();
        lock (sync)
        {
            if (session.Target is not { } target || !Attached(request.Id, request.SessionId, target.ProcessId))
                throw new InvalidOperationException("Attach this trainer before opening its internal menu.");
            if (Unsupported(target, session.MemoryState!) is { } reason) throw new InvalidOperationException(reason + " Use the desktop menu.");
            surface?.CloseMenu();
            startupError = null;
            starting = EnsureStarted(request.Id, request.SessionId, target, window);
            menuToken = token;
        }
        try
        {
            await starting.ConfigureAwait(false);
            lock (sync)
            {
                if (menuToken != token || surface is null) throw new InvalidOperationException("The internal menu closed while starting.");
                return new { success = true, token, message = "Internal menu renderer is ready." };
            }
        }
        catch
        {
            lock (sync) { if (menuToken == token) menuToken = null; }
            throw;
        }
    }

    public InternalMenuState MenuFrame(InternalMenuRequest request)
    {
        var window = readWindow();
        lock (sync)
        {
            if (surface is null || menuToken != request.Token || !surface.Matches(request with { Token = surface.Token }))
                throw new InvalidOperationException("This internal menu has closed.");
            gameWindow = window;
            nextWindowCheck = InternalMenuSurface.GetTickCount64() + 200;
            return surface.Update(request, window);
        }
    }

    public void StopMenu(InternalMenuRequest request)
    {
        lock (sync)
        {
            if (surface is null || menuToken != request.Token || !surface.Matches(request with { Token = surface.Token })) return;
            menuToken = null;
            surface.CloseMenu();
            if (!retainDx12Queue && (run is null || mode == "desktop")) CloseSurface();
        }
    }

    public DrawingRouteStatus DrawingMode(DrawingModeRequest request)
    {
        lock (sync)
        {
            if (session.Target is not { } target || !Attached(request.Id, request.SessionId, target.ProcessId))
                throw new InvalidOperationException("Choose the drawing renderer for the currently attached game.");
            string nextMode = request.Mode ?? mode, nextRenderer = request.Renderer ?? renderer;
            if (nextMode is not ("auto" or "internal" or "desktop")) throw new ArgumentException("Choose automatic, in-game or desktop drawing.");
            int selection = InternalRenderer.Parse(nextRenderer);
            if (nextMode != mode || nextRenderer != renderer)
            {
                mode = nextMode;
                if (renderer != nextRenderer)
                {
                    renderer = nextRenderer;
                    retainDx12Queue = false;
                    surface?.SetRenderer(selection);
                    if (menuToken is null && run is null) CloseSurface();
                }
                startupError = null;
                waitingSince = 0;
                if (mode == "desktop")
                {
                    retainDx12Queue = false;
                    surface?.PublishDrawing(null, 0);
                    if (menuToken is null) CloseSurface();
                }
                if (frame is not null)
                {
                    status = null;
                    Route(InternalMenuSurface.GetTickCount64(), publish: true);
                }
                else SetStatus(Idle(request.SessionId, target.ProcessId));
            }
            return status is not null && status.Mode == mode ? status : Idle(request.SessionId, target.ProcessId);
        }
    }

    public void Draw(ScriptDrawingUpdate update)
    {
        lock (sync)
        {
            // Recheck after taking the same lock as EndRun/Reset. A frame accepted by the
            // worker gate just before cancellation must not repopulate a cleared surface.
            if (!gate.IsCurrent(update) || !Attached(attachedId(), update.SessionId, update.ProcessId)) return;
            if (run != update.RunId)
            {
                run = update.RunId;
                desktopSequence = 0;
                desktopVisible = false;
            }
            frame = update;
            if (update.Frame is not { Commands.Count: > 0 } content)
            {
                ClearFrame(update);
                return;
            }
            long now = InternalMenuSurface.GetTickCount64();
            deadline = now + content.LifetimeMilliseconds;
            Route(now, publish: true, newFrame: true);
            // Poll receipts even for a script that presents just one frame. Native, desktop
            // and this timer all expire from the original presentation, never from a retry.
            timer ??= new Timer(_ => Tick(), null, 40, 80);
        }
    }

    private void Tick()
    {
        if (!Monitor.TryEnter(sync)) return;
        try
        {
            if (frame is null || !gate.IsCurrent(frame) || !Attached(attachedId(), frame.SessionId, frame.ProcessId)) return;
            Route(InternalMenuSurface.GetTickCount64(), publish: false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // EOF can race a receipt notification during host shutdown. Revoking the
            // frame here also prevents any further timer output to the closed connection.
            timer?.Dispose(); timer = null;
            surface?.PublishDrawing(null, 0);
            frame = null;
        }
        finally { Monitor.Exit(sync); }
    }

    private void Route(long now, bool publish, bool newFrame = false)
    {
        var update = frame!;
        if (now >= deadline)
        {
            ClearFrame(update with { Frame = null });
            return;
        }
        var target = session.Target;
        if (attachedId() is not { } id || target is null || !Attached(id, update.SessionId, update.ProcessId)) return;
        bool fallback = mode == "auto";
        string backend = mode == "internal" ? "waiting" : "desktop", message = "Drawing on the desktop overlay.";
        string fallbackStatus = fallback ? " Using the desktop overlay." : "";
        bool native = false;
        if (mode != "desktop")
        {
            string? reason = Unsupported(target, session.MemoryState!);
            if (reason is null && startupError is null)
            {
                if (gameWindow is null || now >= nextWindowCheck)
                {
                    gameWindow = readWindow();
                    nextWindowCheck = now + 200;
                }
                if (gameWindow.Available && gameWindow.TrainerId == id && gameWindow.SessionId == update.SessionId)
                {
                    try
                    {
                        _ = EnsureStarted(id, update.SessionId, target, gameWindow);
                        surface!.RefreshWindow(gameWindow);
                        if (publish || !ReferenceEquals(submitted, update))
                        {
                            surface.PublishDrawing(update.Frame, deadline, update.RunId);
                            submitted = update;
                        }
                        int receipt = surface.DrawingStatus(now);
                        if (receipt == 12) retainDx12Queue = true;
                        native = gameWindow.Foreground && gameWindow.Visible && !gameWindow.Minimized && receipt > 0;
                        if (native)
                        {
                            backend = receipt == InternalRenderer.OpenGL ? "opengl" : "directx" + receipt;
                            message = $"Drawing inside the game with {InternalRenderer.Label(receipt)}.";
                            waitingSince = 0;
                        }
                        else if (!gameWindow.Foreground || !gameWindow.Visible || gameWindow.Minimized)
                        { backend = "waiting"; message = "Return to the game to show its drawing."; waitingSince = 0; }
                        else if (receipt == -2) message = "Waiting for the DirectX 12 presentation queue. Recreating the game's swap chain can refresh it." + fallbackStatus;
                        else if (receipt < 0) message = "This game surface cannot render the drawing." + fallbackStatus;
                        else
                        {
                            if (waitingSince == 0) waitingSince = now;
                            string selected = InternalRenderer.Label(InternalRenderer.Parse(renderer));
                            if (now - waitingSince < 2500) { backend = "waiting"; message = $"Waiting for a {selected} frame." + fallbackStatus; }
                            else message = $"Waiting for the game to present with {selected}." + fallbackStatus;
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                    { startupError = error.GetBaseException().Message; }
                }
                else { surface?.RefreshWindow(gameWindow); message = "Waiting for the attached game window."; backend = "waiting"; }
            }
            if ((reason ?? startupError) is { } problem)
            {
                surface?.PublishDrawing(null, 0);
                message = problem + fallbackStatus;
            }
        }
        SetStatus(new(update.SessionId, update.ProcessId, mode, backend, message, renderer));
        if (native || mode == "internal")
        {
            if (desktopVisible) Desktop(update with { Frame = null });
        }
        else if (publish || !desktopVisible)
        {
            if (newFrame) Desktop(update);
            else
            {
                int remaining = (int)Math.Min(update.Frame!.LifetimeMilliseconds, deadline - InternalMenuSurface.GetTickCount64());
                if (remaining >= DrawingValidation.MinimumLifetimeMilliseconds)
                    Desktop(update with { Frame = update.Frame with { LifetimeMilliseconds = remaining } });
            }
        }
    }

    private void Desktop(ScriptDrawingUpdate update)
    {
        desktopVisible = update.Frame?.Commands.Count > 0;
        // A route change can insert a clear or restore between two script frames.
        desktopSequence = Math.Max(desktopSequence + 1, update.Sequence);
        emit("script.drawing", update with { Sequence = desktopSequence }).GetAwaiter().GetResult();
    }

    private DrawingRouteStatus Idle(Guid sessionId, int pid) => new(sessionId, pid, mode, "idle", "Waiting for a script to draw.", renderer);
    private void SetStatus(DrawingRouteStatus next)
    {
        if (next == status) return;
        status = next;
        emit("script.drawingStatus", next).GetAwaiter().GetResult();
    }

    private void ClearFrame(ScriptDrawingUpdate update)
    {
        frame = submitted = null;
        deadline = waitingSince = 0;
        timer?.Dispose();
        timer = null;
        // Stop or expiry may arrive between Present and the receipt poll. A verified
        // D3D12 queue can keep observing resizes while both layers are empty. Dropping
        // that observation would make every subsequent script rediscover its queue.
        if (mode != "desktop" && surface?.DrawingStatus(InternalMenuSurface.GetTickCount64()) == 12) retainDx12Queue = true;
        surface?.PublishDrawing(null, 0);
        Desktop(update);
        if (status is not null) SetStatus(Idle(update.SessionId, update.ProcessId));
    }

    public void EndRun(Guid? runId, ScriptDrawingUpdate? clear)
    {
        lock (sync)
        {
            if (runId is not null && run is not null && run != runId) return;
            if (clear is not null) ClearFrame(clear);
            run = null;
            if (menuToken is null && !retainDx12Queue) CloseSurface();
        }
    }

    public void Reset()
    {
        lock (sync)
        {
            timer?.Dispose(); timer = null;
            menuToken = run = null;
            frame = null; gameWindow = null; status = null; startupError = null;
            desktopVisible = false; desktopSequence = nextWindowCheck = waitingSince = deadline = 0;
            mode = renderer = "auto";
            CloseSurface();
        }
    }
}
