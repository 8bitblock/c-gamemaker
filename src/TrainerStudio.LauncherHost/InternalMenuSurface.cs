using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;

namespace TrainerStudio.LauncherHost;

internal sealed record InternalMenuStart(Guid Id, Guid SessionId);
internal sealed record InternalMenuRequest(Guid Id, Guid SessionId, Guid Token, int Width = 0, int Height = 0,
    string? Pixels = null, bool Visible = true);
internal sealed record InternalMenuState(int Status, bool Visible, string Renderer);

internal static class InternalRenderer
{
    public const int OpenGL = 1;
    public static int Parse(string value) => value switch
    {
        "auto" => 0, "opengl" => OpenGL, "directx9" => 9, "directx11" => 11, "directx12" => 12,
        _ => throw new ArgumentException("Choose Auto, DirectX 9, DirectX 11, DirectX 12 or OpenGL.")
    };
    public static string Label(int value) => value switch
    {
        OpenGL => "OpenGL", 9 => "DirectX 9 / 9Ex", 11 => "DirectX 11", 12 => "DirectX 12", _ => "DirectX or OpenGL"
    };
    public static bool Presented(int status, int selection) =>
        status is OpenGL or 9 or 11 or 12 && (selection == 0 || status == selection);
}

/// <summary>The menu bitmap and timed drawing commands use the same game presentation surface.</summary>
internal sealed class InternalMenuSurface : IDisposable
{
    internal const int MaxSide = 640, HeaderSize = 64;
    internal const int DrawOffset = HeaderSize + MaxSide * MaxSide * 4, CommandSize = 576;
    private const string DllName = "TrainerStudio.InternalMenu.dll";
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly Guid trainerId, sessionId;
    private readonly int processId;
    private readonly string mapName;
    private int sequence, drawingSequence, drawingEpoch, renderer;
    private Guid? drawingRun;
    private byte[] commandBuffer = [];
    private long windowHandle;
    private bool visible, hasMenuPixels;
    // Use the same Win32 clock as the injected DLL, including across system sleep.
    [DllImport("kernel32.dll")] internal static extern long GetTickCount64();

    public Guid Token { get; } = Guid.NewGuid();

    public InternalMenuSurface(InternalMenuStart request, int processId, LauncherGameWindow window)
    {
        trainerId = request.Id;
        sessionId = request.SessionId;
        this.processId = processId;
        windowHandle = WindowHandle(window);
        if (windowHandle == 0) throw new InvalidOperationException("Wait for the attached game's window before opening its internal menu.");
        mapName = @"Local\TrainerStudio.Menu." + Token.ToString("N");
        mapping = MemoryMappedFile.CreateNew(mapName, DrawOffset + HeaderSize + DrawingValidation.MaximumCommands * CommandSize, MemoryMappedFileAccess.ReadWrite);
        try { view = mapping.CreateViewAccessor(); }
        catch { mapping.Dispose(); throw; }
        view.Write(0, 0x31554E4D);
        view.Write(4, Environment.ProcessId);
        view.Write(8, windowHandle);
        view.Write(16, GetTickCount64());
        view.Write(44, 2); // Extended mapping, with independent drawing visibility, expiry and presentation receipt.
    }

    public void Start(ProcessEntry target, Action authorize)
    {
        string dll = FindRuntime();
        // Keep the same file in place from PE validation through LoadLibraryW.
        using var file = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);
        // Qualify the optional WOA layout before the first menu or drawing frame.
        // FileShare.Read keeps its verified executable in place through injection.
        using var game = Path.GetFileName(target.ExecutablePath).Equals(GlacierNativeBuild.Module, StringComparison.OrdinalIgnoreCase)
            ? new FileStream(target.ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        if (game is not null && GlacierNativeBuild.IsQualifiedSha256(Convert.ToHexString(SHA256.HashData(game))))
            view.Write(60, 1);
        bool OwnRuntime(string path)
        {
            if (!Path.GetFileName(path).Equals(DllName, StringComparison.OrdinalIgnoreCase)) return false;
            if (!path.Equals(dll, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Another build of the internal renderer is loaded. Restart the game to use this copy of Trainer Studio.");
            return true;
        }
        AttachedRuntimeInjection.Inject(target.ProcessId, target.StartTimeUtcTicks, target.ExecutablePath, dll, mapName, null,
            OwnRuntime, "Internal renderer", TimeSpan.FromSeconds(12), authorize, exactStartTime: true);
    }

    private static string FindRuntime()
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "helper-runtime", "attach", "InternalMenu", DllName);
        if (File.Exists(dll)) return dll;
        // Only development builds may use the repository's native build output.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "TrainerStudio.sln"))) continue;
            dll = Path.Combine(directory.FullName, ".cache", "internal-menu-runtime", DllName);
            if (File.Exists(dll) && new[] { "TrainerStudio.LauncherHost", "TrainerStudio.MakerHost" }.Any(host =>
                AppContext.BaseDirectory.StartsWith(Path.Combine(directory.FullName, "src", host, "bin") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))) return dll;
            break;
        }
        throw new FileNotFoundException("This copy of Trainer Studio is missing its internal renderer. Rebuild the native component or use a complete package.");
    }

    public bool Matches(InternalMenuRequest request) =>
        request.Token == Token && request.Id == trainerId && request.SessionId == sessionId;

    private long WindowHandle(LauncherGameWindow window) =>
        window.Available && window.TrainerId == trainerId && window.SessionId == sessionId && window.ProcessId == processId &&
        long.TryParse(window.WindowId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long handle) ? handle : 0;

    // Called under the host's menu lock. The game reads an even sequence, copies the pixels,
    // then checks that the same sequence is still published before using them.
    public InternalMenuState Update(InternalMenuRequest request, LauncherGameWindow window)
    {
        long handle = WindowHandle(window);
        bool show = request.Visible && handle != 0 && window.Foreground && window.Visible && !window.Minimized;
        if (request.Pixels is { } encoded)
        {
            if (request.Width is < 1 or > MaxSide || request.Height is < 1 or > MaxSide)
                throw new ArgumentException("The menu bitmap is outside the supported dimensions.");
            int size = request.Width * request.Height * 4;
            if (encoded.Length != (size + 2) / 3 * 4) throw new ArgumentException("The menu bitmap length does not match its dimensions.");
            byte[] pixels = Convert.FromBase64String(encoded);
            if (pixels.Length != size) throw new ArgumentException("Incomplete menu bitmap.");
            if (sequence >= int.MaxValue - 2) sequence = 0;
            view.Write(28, ++sequence);
            Thread.MemoryBarrier();
            view.Write(32, request.Width);
            view.Write(36, request.Height);
            view.WriteArray(HeaderSize, pixels, 0, pixels.Length);
            Thread.MemoryBarrier();
            view.Write(28, ++sequence);
            hasMenuPixels = true;
        }
        else if (request.Width != 0 || request.Height != 0) throw new ArgumentException("The menu frame is missing its bitmap.");

        show &= hasMenuPixels;
        if (!show || handle != windowHandle)
        {
            view.Write(24, 0);
            if (visible || handle != windowHandle)
            {
                view.Write(40, 0);
                view.Write(48, 0L);
            }
        }
        windowHandle = handle;
        view.Write(8, handle);
        long now = GetTickCount64();
        view.Write(16, now);
        Thread.MemoryBarrier();
        view.Write(24, show ? 1 : 0);
        visible = show;
        int status = view.ReadInt32(40);
        if (status > 0 && (!InternalRenderer.Presented(status, renderer) || now - view.ReadInt64(48) > 2500)) status = 0;
        return new(status, show && status > 0, InternalRenderer.Label(renderer));
    }

    public void SetRenderer(int selection)
    {
        if (renderer == selection) return;
        renderer = selection;
        view.Write(56, renderer);
        view.Write(40, 0);
        view.Write(48, 0L);
        view.Write(DrawOffset + 32, 0);
        view.Write(DrawOffset + 40, 0L);
    }

    public void CloseMenu()
    {
        view.Write(24, 0);
        view.Write(40, 0);
        view.Write(48, 0L);
        hasMenuPixels = visible = false;
    }

    public void RefreshWindow(LauncherGameWindow window)
    {
        long handle = WindowHandle(window);
        if (handle != windowHandle)
        {
            view.Write(24, 0);
            view.Write(40, 0);
            view.Write(48, 0L);
            view.Write(DrawOffset + 32, 0);
            view.Write(DrawOffset + 40, 0L);
            windowHandle = handle;
            view.Write(8, handle);
        }
        view.Write(16, GetTickCount64());
    }

    public int DrawingStatus(long now)
    {
        int status = view.ReadInt32(DrawOffset + 32);
        long presented = view.ReadInt64(DrawOffset + 40);
        return status > 0 && (!InternalRenderer.Presented(status, renderer) || presented <= 0 || now - presented > 2500) ? 0 : status;
    }

    public void PublishDrawing(DrawingFrame? frame, long deadline, Guid? runId = null)
    {
        // The broker validated this complete frame before it reached the host. Lower extended
        // primitives to the native shared-memory base primitives (line, box, circle, text) so
        // DX9/DX11/DX12/OpenGL render every shape without breaking the 576-byte binary ABI.
        var expanded = ExpandForNative(frame);
        int count = expanded.Count;
        int byteCount = count * CommandSize;
        if (byteCount > commandBuffer.Length) commandBuffer = new byte[byteCount];
        for (int i = 0; i < count; ++i)
            Encode(expanded[i], commandBuffer.AsSpan(i * CommandSize, CommandSize));
        if (drawingSequence >= int.MaxValue - 2) drawingSequence = 0;
        view.Write(DrawOffset, ++drawingSequence);
        Thread.MemoryBarrier();
        view.Write(DrawOffset + 4, count);
        view.Write(DrawOffset + 8, frame?.Width ?? 0);
        view.Write(DrawOffset + 16, frame?.Height ?? 0);
        view.Write(DrawOffset + 24, count == 0 ? 0L : deadline);
        if (count == 0 || drawingEpoch == 0 || drawingRun != runId)
        {
            drawingRun = count == 0 ? null : runId;
            drawingEpoch = drawingEpoch == int.MaxValue ? 1 : drawingEpoch + 1;
            view.Write(DrawOffset + 36, drawingEpoch);
            view.Write(DrawOffset + 32, 0);
            view.Write(DrawOffset + 40, 0L);
        }
        if (byteCount > 0) view.WriteArray(DrawOffset + HeaderSize, commandBuffer, 0, byteCount);
        Thread.MemoryBarrier();
        view.Write(DrawOffset, ++drawingSequence);
    }

    private static List<DrawingCommand> ExpandForNative(DrawingFrame? frame)
    {
        var output = new List<DrawingCommand>();
        if (frame is null || frame.Commands.Count == 0) return output;
        void Emit(DrawingCommand cmd)
        {
            if (output.Count < DrawingValidation.MaximumCommands) output.Add(cmd);
        }
        foreach (var cmd in frame.Commands)
        {
            if (output.Count >= DrawingValidation.MaximumCommands) break;
            switch (cmd.Kind)
            {
                case "line" or "box" or "circle":
                    Emit(cmd);
                    break;
                case "text":
                    if (!string.IsNullOrEmpty(cmd.Background))
                    {
                        double approxW = Math.Max(20, cmd.Text.Length * cmd.FontSize * 0.62) + 10;
                        double approxH = cmd.FontSize + 6;
                        double bx = cmd.Align == "center" ? cmd.X - approxW * 0.5 : cmd.Align == "right" ? cmd.X - approxW : cmd.X;
                        Emit(new("box", X: bx, Y: cmd.Y, Width: approxW, Height: approxH, Color: cmd.Background, Filled: true));
                        Emit(cmd with { X = bx + 5, Y = cmd.Y + 3, Background = null });
                    }
                    else
                    {
                        Emit(cmd);
                    }
                    break;
                case "cornerBox":
                {
                    double x = cmd.X, y = cmd.Y, w = cmd.Width, h = cmd.Height;
                    double cl = Math.Min(cmd.CornerLength ?? Math.Max(6, Math.Min(w, h) * 0.25), Math.Min(w, h) * 0.45);
                    double t = cmd.Thickness;
                    Emit(new("line", X: x, Y: y, X2: x + cl, Y2: y, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x, Y: y, X2: x, Y2: y + cl, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x + w - cl, Y: y, X2: x + w, Y2: y, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x + w, Y: y, X2: x + w, Y2: y + cl, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x, Y: y + h, X2: x + cl, Y2: y + h, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x, Y: y + h - cl, X2: x, Y2: y + h, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x + w - cl, Y: y + h, X2: x + w, Y2: y + h, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: x + w, Y: y + h - cl, X2: x + w, Y2: y + h, Color: cmd.Color, Thickness: t));
                    break;
                }
                case "crosshair":
                {
                    double r = cmd.Radius > 0 ? cmd.Radius : 10, g = cmd.Gap ?? 4, t = cmd.Thickness;
                    Emit(new("line", X: cmd.X - g - r, Y: cmd.Y, X2: cmd.X - g, Y2: cmd.Y, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: cmd.X + g, Y: cmd.Y, X2: cmd.X + g + r, Y2: cmd.Y, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: cmd.X, Y: cmd.Y - g - r, X2: cmd.X, Y2: cmd.Y - g, Color: cmd.Color, Thickness: t));
                    Emit(new("line", X: cmd.X, Y: cmd.Y + g, X2: cmd.X, Y2: cmd.Y + g + r, Color: cmd.Color, Thickness: t));
                    Emit(new("circle", X: cmd.X, Y: cmd.Y, Radius: 1.5, Color: cmd.Color, Filled: true));
                    break;
                }
                case "healthBar" or "progressBar":
                {
                    double max = Math.Max(0.0001, cmd.Max ?? 100);
                    double ratio = Math.Clamp((cmd.Current ?? 0) / max, 0, 1);
                    string fillColor = cmd.Kind == "healthBar"
                        ? (ratio > 0.6 ? "#22C55E" : ratio > 0.3 ? "#F59E0B" : "#EF4444")
                        : cmd.Color;
                    string bgColor = cmd.Background ?? "#090D14E0";
                    Emit(new("box", X: cmd.X - 1, Y: cmd.Y - 1, Width: cmd.Width + 2, Height: cmd.Height + 2, Color: bgColor, Filled: true));
                    if (ratio > 0)
                        Emit(new("box", X: cmd.X, Y: cmd.Y, Width: cmd.Width * ratio, Height: cmd.Height, Color: fillColor, Filled: true));
                    Emit(new("box", X: cmd.X - 1, Y: cmd.Y - 1, Width: cmd.Width + 2, Height: cmd.Height + 2, Color: "#FFFFFF40", Thickness: 1));
                    break;
                }
                case "polygon":
                {
                    if (cmd.Points is { Count: >= 2 } pts)
                    {
                        for (int i = 0; i < pts.Count - 1; i++)
                            Emit(new("line", X: pts[i].X, Y: pts[i].Y, X2: pts[i + 1].X, Y2: pts[i + 1].Y, Color: cmd.Color, Thickness: cmd.Thickness));
                        if (cmd.Filled && pts.Count >= 3)
                            Emit(new("line", X: pts[^1].X, Y: pts[^1].Y, X2: pts[0].X, Y2: pts[0].Y, Color: cmd.Color, Thickness: cmd.Thickness));
                    }
                    break;
                }
            }
        }
        return output;
    }

    private static void Encode(DrawingCommand command, Span<byte> buffer)
    {
        buffer.Clear();
        int kind = command.Kind switch { "line" => 1, "box" => 2, "circle" => 3, "text" => 4, _ => throw new ArgumentException("Unknown drawing primitive.") };
        uint color = uint.Parse(command.Color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (command.Color.Length == 7) color = (color << 8) | 255;
        BinaryPrimitives.WriteInt32LittleEndian(buffer, kind);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[4..], color);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[8..], (float)command.X);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[12..], (float)command.Y);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[16..], (float)command.X2);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[20..], (float)command.Y2);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[24..], (float)command.Width);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[28..], (float)command.Height);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[32..], (float)command.Radius);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[36..], (float)command.Thickness);
        BinaryPrimitives.WriteSingleLittleEndian(buffer[40..], (float)command.FontSize);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[44..], command.Filled ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[48..], command.Text.Length);
        MemoryMarshal.AsBytes(command.Text.AsSpan()).CopyTo(buffer[52..]);
    }

    public void Dispose()
    {
        view.Write(24, 0);
        view.Write(DrawOffset + 24, 0L);
        view.Write(16, 0L);
        view.Dispose();
        mapping.Dispose();
    }
}
