using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal sealed record HustleSessionStatus(string State, string Message, int? ProcessId = null, string? StartTimeUtcTicks = null);
internal sealed record HustleStartRequest(Guid Id = default, Guid ProjectId = default, int? ProcessId = null, string? StartTimeUtcTicks = null, bool CloseExisting = false);

internal static class HustleSessionLaunch
{
    private static readonly SemaphoreSlim LaunchGate = new(1, 1);
    private const string CloseMessage = "HUSTLE is running without the trainer session. Save or finish your match, then restart HUSTLE through the trainer.";

    internal static bool Applies(GameProfile profile) =>
        string.Equals(Path.GetFileName(profile.ExecutablePath), "YourOnlyMoveIsHUSTLE.exe", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(profile.LaunchExecutablePath, "project-file:YomiSession.exe", StringComparison.OrdinalIgnoreCase);

    internal static HustleSessionStatus? Read(GameProfile profile)
    {
        if (!Applies(profile)) return null;
        var launcher = AdapterLaunch.FindProjectLauncher(profile)!;
        var games = new List<(int Id, string Ticks)>();
        foreach (var process in Process.GetProcessesByName("YourOnlyMoveIsHUSTLE"))
            using (process)
            {
                try
                {
                    if (SameFile(process.MainModule?.FileName, profile.ExecutablePath))
                        games.Add((process.Id, Ticks(process)));
                }
                catch (Exception ex) when (ProcessUnavailable(ex)) { }
            }
        if (games.Count > 1) return new("multiple", "Multiple copies of HUSTLE are running. Close the extra copies before starting a trainer session.");
        bool companion = false;
        foreach (var process in Process.GetProcessesByName("YomiSession"))
            using (process)
            {
                try
                {
                    // Maker, separate players and imported projects can store the same verified companion in different folders.
                    if (process.MainModule?.FileName is { } path)
                    {
                        ProjectFileStore.Verify(launcher with { StoredPath = path });
                        companion = true;
                    }
                }
                catch (Exception ex) when (ProcessUnavailable(ex) || ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
        if (games.Count == 0) return companion ? new("starting", "Waiting for the HUSTLE trainer session to start.") : new("stopped", "Start HUSTLE through the trainer to use its controls.");
        var game = games[0];
        if (companion && HasCommandPipe(game.Id, game.Ticks))
            return new("ready", "HUSTLE trainer session is ready.", game.Id, game.Ticks);
        return companion ? new("starting", "HUSTLE is starting its trainer session.", game.Id, game.Ticks) :
            new("unmanaged", CloseMessage, game.Id, game.Ticks);
    }

    internal static void RequireReady(GameProfile profile, ProcessEntry target)
    {
        if (Read(profile) is not { } status) return;
        if (status.State != "ready" || status.ProcessId != target.ProcessId ||
            status.StartTimeUtcTicks != target.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture))
            throw new InvalidOperationException(status.State == "ready" ? "HUSTLE restarted. Refresh and select the current trainer session." : status.Message);
    }

    internal static async Task<HustleSessionStatus> StartAsync(GameProfile profile, HustleStartRequest request)
    {
        if (!Applies(profile)) throw new InvalidOperationException("This project has no HUSTLE trainer session.");
        await LaunchGate.WaitAsync();
        try
        {
            var state = Read(profile)!;
            if (state.State == "ready") return state;
            if (state.State == "multiple") throw new InvalidOperationException(state.Message);
            if (state.State == "starting") return await WaitForReadyAsync(profile, null);
            if (state.State == "unmanaged" && !request.CloseExisting) throw new InvalidOperationException(state.Message);
            // Validate the launch assets and accepted build before closing an existing game.
            var start = await AdapterLaunch.CreateStartInfoAsync(profile);
            if (request.CloseExisting)
            {
                if (state.State != "unmanaged" || request.ProcessId != state.ProcessId || request.StartTimeUtcTicks != state.StartTimeUtcTicks)
                    throw new InvalidOperationException("The HUSTLE process changed. Refresh the trainer before restarting.");
                await CloseConfirmedAsync(profile, state);
            }
            state = Read(profile)!;
            if (state.State == "ready") return state;
            if (state.State == "starting") return await WaitForReadyAsync(profile, null);
            if (state.State != "stopped") throw new InvalidOperationException(state.Message);
            start.Environment["TRAINER_STUDIO_HUSTLE_MANAGED_LAUNCH"] = "1";
            start.RedirectStandardError = true;
            using var companion = Process.Start(start) ?? throw new InvalidOperationException("The HUSTLE session launcher could not start.");
            return await WaitForReadyAsync(profile, companion);
        }
        finally { LaunchGate.Release(); }
    }

    private static async Task CloseConfirmedAsync(GameProfile profile, HustleSessionStatus expected)
    {
        using var game = Process.GetProcessById(expected.ProcessId!.Value);
        if (Ticks(game) != expected.StartTimeUtcTicks || !SameFile(game.MainModule?.FileName, profile.ExecutablePath) ||
            Read(profile) != expected)
            throw new InvalidOperationException("The HUSTLE session changed. Refresh the trainer before restarting.");
        if (!game.CloseMainWindow())
            throw new InvalidOperationException("HUSTLE did not accept the close request. Close it in-game, then start the trainer session.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await game.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException("HUSTLE is still open. Finish closing it in-game, then start the trainer session."); }
    }

    private static async Task<HustleSessionStatus> WaitForReadyAsync(GameProfile profile, Process? companion)
    {
        // Steam startup and the Godot bridge each have their own handshake timeout.
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(70))
        {
            var state = Read(profile)!;
            if (state.State == "ready") return state;
            if (companion?.HasExited == true)
            {
                string error = (await companion.StandardError.ReadToEndAsync()).Trim();
                throw new InvalidOperationException(error.Length != 0 ? error : "The HUSTLE session launcher exited before connecting. Check Steam and try again.");
            }
            if (state.State == "multiple" || companion == null && state.State != "starting")
                throw new InvalidOperationException(state.Message);
            await Task.Delay(300);
        }
        throw new TimeoutException("HUSTLE did not finish connecting. Check Steam and the game window, then refresh the trainer.");
    }

    private static string Ticks(Process game) => game.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
    private static bool SameFile(string? left, string right) => left != null && string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    private static bool ProcessUnavailable(Exception ex) => ex is Win32Exception or InvalidOperationException or NotSupportedException;

    // Observe readiness without connecting: an actual connection belongs to a control. A busy single-instance pipe is also alive.
    private static bool HasCommandPipe(int pid, string ticks) =>
        WaitNamedPipe($@"\\.\pipe\TrainerStudio.Yomi.{pid}.{ticks}", 1) || Marshal.GetLastWin32Error() == 121;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string name, uint timeout);
}
