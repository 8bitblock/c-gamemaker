using System.IO.MemoryMappedFiles;
using TrainerStudio.Core;
using TrainerStudio.App.Services;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public class InternalMenuSurfaceTests
{
    [Theory]
    [InlineData("directx9", 9, "DirectX 9 / 9Ex")]
    [InlineData("directx11", 11, "DirectX 11")]
    [InlineData("directx12", 12, "DirectX 12")]
    [InlineData("opengl", 1, "OpenGL")]
    public void RendererSelectionAcceptsOnlyFreshMatchingPaintReceipts(string choice, int code, string label)
    {
        var start = new InternalMenuStart(Guid.NewGuid(), Guid.NewGuid());
        var window = new LauncherGameWindow(start.Id, start.SessionId, 137, "123", true, "12AB", true, false, true);
        using var surface = new InternalMenuSurface(start, 137, window);
        using var peer = MemoryMappedFile.OpenExisting(@"Local\TrainerStudio.Menu." + surface.Token.ToString("N"));
        using var view = peer.CreateViewAccessor();
        surface.SetRenderer(InternalRenderer.Parse(choice));
        Assert.Equal(code, view.ReadInt32(56));
        Assert.Equal(label, InternalRenderer.Label(code));
        long now = InternalMenuSurface.GetTickCount64();
        view.Write(InternalMenuSurface.DrawOffset + 40, now);
        view.Write(InternalMenuSurface.DrawOffset + 32, code);
        Assert.Equal(code, surface.DrawingStatus(now));
        Assert.Equal(0, surface.DrawingStatus(now + 2501));
        view.Write(InternalMenuSurface.DrawOffset + 32, code == 9 ? 11 : 9);
        Assert.Equal(0, surface.DrawingStatus(now));
        surface.SetRenderer(0);
        view.Write(InternalMenuSurface.DrawOffset + 40, now);
        view.Write(InternalMenuSurface.DrawOffset + 32, code);
        Assert.Equal(code, surface.DrawingStatus(now));
        view.Write(InternalMenuSurface.DrawOffset + 32, 99);
        Assert.Equal(0, surface.DrawingStatus(now));
    }

    [Fact]
    public void EncodesFullViewportCommandsWithDeadlinesAndIndependentMenuVisibility()
    {
        var start = new InternalMenuStart(Guid.NewGuid(), Guid.NewGuid());
        var window = new LauncherGameWindow(start.Id, start.SessionId, 137, "123", true, "12AB", true, false, true);
        using var surface = new InternalMenuSurface(start, 137, window);
        using var peer = MemoryMappedFile.OpenExisting(@"Local\TrainerStudio.Menu." + surface.Token.ToString("N"));
        using var view = peer.CreateViewAccessor();
        const int drawing = InternalMenuSurface.DrawOffset, first = drawing + 64, second = first + 576;
        var frame = new DrawingFrame(1280, 720, [
            new("box", X: 20.5, Y: 30, Width: 44, Height: 110, Color: "#12345680", Thickness: 2, Filled: true),
            new("text", X: 20, Y: 14, Text: "10 m • 近", Color: "#FFFFFF", FontSize: 15)]);
        long deadline = InternalMenuSurface.GetTickCount64() + 350;
        Guid run = Guid.NewGuid();
        surface.PublishDrawing(frame, deadline, run);
        Assert.Equal(2, view.ReadInt32(44));
        Assert.Equal(2, view.ReadInt32(drawing));
        Assert.Equal(2, view.ReadInt32(drawing + 4));
        Assert.Equal(1280d, view.ReadDouble(drawing + 8));
        Assert.Equal(720d, view.ReadDouble(drawing + 16));
        Assert.Equal(deadline, view.ReadInt64(drawing + 24));
        Assert.Equal(1, view.ReadInt32(drawing + 36));
        Assert.Equal(2, view.ReadInt32(first));
        Assert.Equal(0x12345680u, view.ReadUInt32(first + 4));
        Assert.Equal(20.5f, view.ReadSingle(first + 8));
        Assert.Equal(44f, view.ReadSingle(first + 24));
        Assert.Equal(110f, view.ReadSingle(first + 28));
        Assert.Equal(2f, view.ReadSingle(first + 36));
        Assert.Equal(1, view.ReadInt32(first + 44));
        Assert.Equal(4, view.ReadInt32(second));
        Assert.Equal(0xFFFFFFFFu, view.ReadUInt32(second + 4));
        var textBytes = new byte[view.ReadInt32(second + 48) * 2];
        view.ReadArray(second + 52, textBytes, 0, textBytes.Length);
        Assert.Equal("10 m • 近", System.Text.Encoding.Unicode.GetString(textBytes));
        surface.CloseMenu();
        Assert.Equal(0, view.ReadInt32(24));
        Assert.Equal(deadline, view.ReadInt64(drawing + 24));
        surface.PublishDrawing(frame, deadline + 10, run);
        Assert.Equal(1, view.ReadInt32(drawing + 36));
        surface.PublishDrawing(null, 0);
        Assert.Equal(0, view.ReadInt32(drawing + 4));
        Assert.Equal(0, view.ReadInt64(drawing + 24));
        Assert.Equal(2, view.ReadInt32(drawing + 36));
        surface.PublishDrawing(frame, deadline + 20, run);
        Assert.Equal(3, view.ReadInt32(drawing + 36));
    }

    [Fact]
    public async Task AutomaticDrawingAndMenuShareOneLoadAndClearIndependently()
    {
        Guid id = Guid.NewGuid(), sessionId = Guid.NewGuid(), run = Guid.NewGuid();
        var target = new ProcessEntry(137, "fixture", @"C:\fixture\game.exe", 123, "x64");
        var memory = new MemoryStatus(sessionId, target.ProcessId, "x64", true, true, false, target.ExecutablePath);
        await using var session = new SessionCoordinator();
        typeof(SessionCoordinator).GetProperty(nameof(session.Target))!.SetValue(session, target);
        typeof(SessionCoordinator).GetProperty(nameof(session.MemoryState))!.SetValue(session, memory);
        var gate = new ScriptDrawingGate();
        var window = new LauncherGameWindow(id, sessionId, target.ProcessId, "123", true, "12AB", true, false, false);
        var loaded = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openGL = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new System.Collections.Concurrent.ConcurrentQueue<ScriptDrawingUpdate>();
        int loads = 0;
        var graphics = new InternalGraphicsSession(session, () => id, () => window, gate, (name, value) =>
        {
            if (name == "script.drawing") desktop.Enqueue((ScriptDrawingUpdate)value!);
            if (value is DrawingRouteStatus { Backend: "directx12" }) native.TrySetResult();
            if (value is DrawingRouteStatus { Backend: "opengl" }) openGL.TrySetResult();
            return Task.CompletedTask;
        }, (surface, _, authorize) => { authorize(); Interlocked.Increment(ref loads); loaded.TrySetResult(surface.Token); });
        try
        {
            gate.Begin(run, target, memory);
            var update = new ScriptDrawingUpdate(run, sessionId, target.ProcessId, 1, new(1920, 1080, [new("circle", Radius: 50)], 2000));
            Assert.True(gate.Accept(update, target, memory));
            graphics.Draw(update);
            Guid mapping = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var peer = MemoryMappedFile.OpenExisting(@"Local\TrainerStudio.Menu." + mapping.ToString("N"));
            using var view = peer.CreateViewAccessor();
            Assert.Equal(0, view.ReadInt32(24)); // Drawing was armed with the game background and the menu closed.
            Assert.Equal(1, view.ReadInt32(InternalMenuSurface.DrawOffset + 4));
            Assert.Equal(update, Assert.Single(desktop));
            window = window with { Foreground = true };
            view.Write(InternalMenuSurface.DrawOffset + 40, InternalMenuSurface.GetTickCount64());
            view.Write(InternalMenuSurface.DrawOffset + 32, 12);
            await native.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal("directx12", graphics.DrawingMode(new(id, sessionId)).Backend);
            Assert.Null(desktop.Last().Frame);
            graphics.EndRun(run, gate.End(run));
            Assert.Equal(0, view.ReadInt64(InternalMenuSurface.DrawOffset + 24));
            Assert.True(view.ReadInt64(16) > 0); // The closed menu retains only the confirmed DX12 queue observation.
            run = Guid.NewGuid();
            gate.Begin(run, target, memory);
            update = update with { RunId = run };
            Assert.True(gate.Accept(update, target, memory));
            graphics.Draw(update);
            Assert.Equal(1, view.ReadInt32(InternalMenuSurface.DrawOffset + 4));
            Assert.Equal(1, Volatile.Read(ref loads));
            var menu = await graphics.StartMenuAsync(new(id, sessionId));
            Guid token = System.Text.Json.JsonSerializer.SerializeToElement(menu).GetProperty("token").GetGuid();
            var menuInput = new InternalMenuRequest(id, sessionId, token, 1, 1, "/////w==");
            graphics.MenuFrame(menuInput);
            Assert.Equal(1, view.ReadInt32(24));
            // The old hook stays attached while Windows replaces the game's window.
            // A script may publish once in this gap and never issue another Present.
            window = window with { Available = false };
            graphics.MenuFrame(menuInput with { Pixels = null, Width = 0, Height = 0, Visible = false });
            var replacement = update with { Sequence = 2, Frame = update.Frame! with { Width = 1600 } };
            Assert.True(gate.Accept(replacement, target, memory));
            graphics.Draw(replacement);
            Assert.Equal(1920d, view.ReadDouble(InternalMenuSurface.DrawOffset + 8));
            window = window with { Available = true, WindowId = "4567" };
            Assert.True(SpinWait.SpinUntil(() => view.ReadDouble(InternalMenuSurface.DrawOffset + 8) == 1600, 1000));
            Assert.Equal(0x4567, view.ReadInt64(8));
            graphics.StopMenu(menuInput);
            Assert.Equal(0, view.ReadInt32(24));
            Assert.Equal(1, view.ReadInt32(InternalMenuSurface.DrawOffset + 4));
            Assert.Equal(1, Volatile.Read(ref loads));
            Assert.Throws<InvalidOperationException>(() => graphics.MenuFrame(menuInput));
            Assert.Throws<ArgumentException>(() => graphics.DrawingMode(new(id, sessionId, Renderer: "unsupported")));
            var glSelection = graphics.DrawingMode(new(id, sessionId, Renderer: "opengl"));
            Assert.Equal("opengl", glSelection.Renderer);
            Assert.Equal(InternalRenderer.OpenGL, view.ReadInt32(56));
            Assert.Equal(0, view.ReadInt32(InternalMenuSurface.DrawOffset + 32));
            view.Write(InternalMenuSurface.DrawOffset + 40, InternalMenuSurface.GetTickCount64());
            view.Write(InternalMenuSurface.DrawOffset + 32, InternalRenderer.OpenGL);
            await openGL.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal("opengl", graphics.DrawingMode(new(id, sessionId)).Backend);
            graphics.DrawingMode(new(id, sessionId, "desktop"));
            Assert.Equal(0, view.ReadInt64(16));
            Assert.NotNull(desktop.Last().Frame);
            Assert.True(desktop.Last().Sequence > update.Sequence);
            var internalOnly = graphics.DrawingMode(new(id, sessionId, "internal", "directx12"));
            Assert.Equal("internal", internalOnly.Mode);
            Assert.Equal("waiting", internalOnly.Backend);
            Assert.DoesNotContain("desktop", internalOnly.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(desktop.Last().Frame);
            graphics.EndRun(run, gate.End(run));
            Assert.Null(desktop.Last().Frame);
        }
        finally { graphics.Reset(); }
    }

    [Fact]
    public void PublishesWholeFramesAndRevokesVisibilityOnFocusLossOrClose()
    {
        var start = new InternalMenuStart(Guid.NewGuid(), Guid.NewGuid());
        var window = new LauncherGameWindow(start.Id, start.SessionId, 137, "123", true, "12AB", true, false, true);
        var surface = new InternalMenuSurface(start, 137, window);
        using var peer = MemoryMappedFile.OpenExisting(@"Local\TrainerStudio.Menu." + surface.Token.ToString("N"));
        using var view = peer.CreateViewAccessor();
        var request = new InternalMenuRequest(start.Id, start.SessionId, surface.Token);
        try
        {
            Assert.False(surface.Matches(request with { Token = Guid.NewGuid() }));
            Assert.False(surface.Matches(request with { SessionId = Guid.NewGuid() }));
            Assert.True(surface.Matches(request));
            Assert.Equal(0x31554E4D, view.ReadInt32(0));
            Assert.Equal(0, view.ReadInt32(24));
            byte[] pixels = [255, 32, 10, 255, 13, 24, 48, 255];
            var frame = request with { Width = 2, Height = 1, Pixels = Convert.ToBase64String(pixels) };
            Assert.False(surface.Update(frame, window).Visible); // DXGI has yet to present.
            Assert.Equal(0x12AB, view.ReadInt64(8));
            Assert.Equal(1, view.ReadInt32(24));
            Assert.Equal(2, view.ReadInt32(28));
            var copied = new byte[pixels.Length];
            view.ReadArray(64, copied, 0, copied.Length);
            Assert.Equal(pixels, copied);
            Assert.Throws<ArgumentException>(() => surface.Update(frame with { Width = 1 }, window));
            Assert.Equal(2, view.ReadInt32(28));
            view.Write(40, 11);
            view.Write(48, InternalMenuSurface.GetTickCount64());
            Assert.True(surface.Update(request, window).Visible);
            surface.SetRenderer(InternalRenderer.OpenGL);
            Assert.Equal(0, surface.Update(request, window).Status);
            view.Write(40, 12); // A callback in flight from the previous selection cannot enable input.
            view.Write(48, InternalMenuSurface.GetTickCount64());
            Assert.False(surface.Update(request, window).Visible);
            view.Write(40, InternalRenderer.OpenGL);
            var openGL = surface.Update(request, window);
            Assert.True(openGL.Visible);
            Assert.Equal("OpenGL", openGL.Renderer);
            view.Write(48, InternalMenuSurface.GetTickCount64() - 5000);
            Assert.Equal(0, surface.Update(request, window).Status);
            Assert.False(surface.Update(request, window with { Foreground = false }).Visible);
            Assert.Equal(0, view.ReadInt32(24));
            surface.Update(request, window with { SessionId = Guid.NewGuid() });
            Assert.Equal(0, view.ReadInt64(8));
            Assert.Equal(0, view.ReadInt32(24));
        }
        finally { surface.Dispose(); }
        Assert.Equal(0, view.ReadInt32(24));
        Assert.Equal(0, view.ReadInt64(16));
    }
}
