using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;

namespace YomiPractice
{
    internal sealed class MultiplayerBridge : IDisposable
    {
        private static readonly string[] assets = { "MultiplayerLoop.gd", "MultiplayerTurn.gd", "MultiplayerControls.gd", "MultiplayerSettings.gd", "LockedMove.gd", "LockMarker.gd", "LockedPrediction.gd", "CombatEditor.gd", NetworkActionFrame.CatalogFile };
        private readonly string session = Guid.NewGuid().ToString("N");
        private readonly string directory;
        private readonly object lifecycle = new object();
        private FileStream sessionLease;
        private Process startingGame;
        private GodotDebugger verifiedConnection;
        private int gamePid;
        private int commandId;
        private bool disposed;

        private MultiplayerBridge()
        {
            directory = Path.Combine(Path.GetTempPath(), "YomiHustleTrainer-" + session);
        }

        public static MultiplayerBridge Prepare(ProcessStartInfo start)
        {
            var bridge = new MultiplayerBridge();
            try
            {
                Directory.CreateDirectory(bridge.directory);
                // Windows removes the companion's lease even if the companion is terminated.
                // The game uses its disappearance to restore edits while the match is still alive.
                string lease = bridge.directory + ".lease";
                bridge.sessionLease = new FileStream(lease, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
                foreach (string name in assets)
                {
                    using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                    {
                        if (source == null) throw new InvalidDataException("Missing trainer component: " + name);
                        using (var dest = new FileStream(Path.Combine(bridge.directory, name), FileMode.CreateNew, FileAccess.Write))
                            source.CopyTo(dest);
                    }
                }
                string path = bridge.directory.Replace('\\', '/');
                start.EnvironmentVariables["YOMI_TRAINER_SESSION_DIR"] = path;
                start.EnvironmentVariables["YOMI_TRAINER_SESSION_ID"] = bridge.session;
                start.EnvironmentVariables["YOMI_TRAINER_SESSION_LEASE"] = lease.Replace('\\', '/');
                start.Arguments += " --script \"" + path + "/MultiplayerLoop.gd\" res://Main.tscn";
                return bridge;
            }
            catch { bridge.Dispose(); throw; }
        }

        public void BindProcess(Process game)
        {
            lock (lifecycle)
            {
                gamePid = game.Id;
                // Keep a separate process handle until the engine has loaded the
                // scripts. A startup failure can outlive the launcher's own handle.
                startingGame = Process.GetProcessById(gamePid);
                startingGame.Exited += GameExited;
                startingGame.EnableRaisingEvents = true;
            }
        }

        public void WaitUntilReady()
        {
            string marker = Path.Combine(directory, "ready");
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(30))
            {
                lock (lifecycle)
                {
                    if (disposed) throw new ObjectDisposedException("MultiplayerBridge");
                    if (startingGame == null || startingGame.HasExited)
                        throw new InvalidOperationException("HUSTLE closed before it opened the multiplayer turn controls.");
                    if (File.Exists(marker))
                    {
                        string[] parts = File.ReadAllText(marker).Split('\n');
                        if (parts.Length != 4 || parts[0] != session ||
                            parts[1] != gamePid.ToString(CultureInfo.InvariantCulture) ||
                            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out commandId) || commandId <= 0 ||
                            parts[3] != "ok")
                            throw new InvalidDataException("HUSTLE could not load the multiplayer turn controls for this session.");
                        ReleaseProcessMonitor();
                        RemoveFiles();
                        return;
                    }
                }
                Thread.Sleep(40);
            }
            throw new TimeoutException("HUSTLE did not initialize the multiplayer turn controls. Close the game and launch it again.");
        }

        private int EndpointId()
        {
            lock (lifecycle)
            {
                if (disposed || commandId == 0) throw new InvalidOperationException("The multiplayer turn connection is unavailable.");
                return commandId;
            }
        }

        internal void VerifyDebugger(GodotDebugger debugger)
        {
            if (!Object.ReferenceEquals(debugger, verifiedConnection))
            {
                int id = EndpointId();
                // WaitUntilReady verified the marker's session nonce and game PID.
                // Use its retained object as the fence even on the first inspection.
                debugger.UseVerifiedFence(id);
                ReadCommandTarget(debugger, id);
                verifiedConnection = debugger;
            }
        }

        internal IDictionary<object, object> ReadSingletonIds(GodotDebugger debugger)
        {
            VerifyDebugger(debugger);
            object raw;
            var properties = ReadCommandTarget(debugger, EndpointId());
            if (!properties.TryGetValue("Members/trainer_singletons", out raw) || !(raw is IDictionary<object, object>))
                throw new InvalidDataException("The HUSTLE session did not expose its current game nodes. Relaunch with the updated companion.");
            return (IDictionary<object, object>)raw;
        }

        public string Execute(GodotDebugger debugger, string action, out bool waiting, string payload = null)
        {
            if (action == CombatFrame.Action) CombatFrame.Validate(payload);
            else if (NetworkActionFrame.IsAction(action)) NetworkActionFrame.Validate(payload, action);
            else if ((action != "mp-ready" && action != "mp-read") || payload != null)
                throw new ArgumentException("Unknown multiplayer turn command.", "action");
            return SendCommand(debugger, action, payload, out waiting);
        }

        // A local reply leaves the existing Singleplayer inspector in charge. Multiplayer reads/settings
        // are resolved in one operation on the game thread, before deciding whether a local edit is valid.
        public string TryMultiplayerFighter(GodotDebugger debugger, string action, int side, int amount)
        {
            bool ignored;
            return SendCommand(debugger, "fighter", String.Format(CultureInfo.InvariantCulture, "{0} {1} {2}", action, side, amount), out ignored);
        }

        private string SendCommand(GodotDebugger debugger, string action, string payload, out bool waiting)
        {
            waiting = false;
            VerifyDebugger(debugger);
            int id = EndpointId();
            string request = Guid.NewGuid().ToString("N");
            debugger.Set(id, "trainer_request", session + "|" + request + "|" + action + (payload == null ? "" : "|" + payload));
            // The first inspection can observe the previous request or a setter in progress.
            // Read the same request to completion. Repeating the setter could dispatch a move twice.
            var timer = Stopwatch.StartNew();
            string[] reply;
            while (true)
            {
                var props = ReadCommandTarget(debugger, id);
                object raw;
                if (!props.TryGetValue("Members/trainer_reply", out raw) || !(raw is string))
                    throw new InvalidDataException("The multiplayer turn connection could not be verified.");
                reply = ((string)raw).Split(new[] { '\n' }, 3);
                if (reply.Length == 3 && reply[0] == request && reply[1] != "pending") break;
                if (timer.Elapsed >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("HUSTLE did not confirm the request. Inspect the current game state before retrying.");
                Thread.Sleep(15);
            }
            if (reply[1] == "error") throw new InvalidOperationException(reply[2]);
            if (action == "fighter" && reply[1] == "local") return null;
            if (reply[1] != "ok" && reply[1] != "waiting") throw new InvalidDataException("Unexpected multiplayer turn response.");
            waiting = reply[1] == "waiting";
            if (waiting && payload != null) throw new InvalidDataException("HUSTLE returned an unexpected waiting state for an action call.");
            return reply[2];
        }

        private IDictionary<string, object> ReadCommandTarget(GodotDebugger debugger, int id)
        {
            var props = debugger.Inspect(id);
            object stamp;
            if (props == null || !props.TryGetValue("Members/trainer_session", out stamp) || !Object.Equals(stamp, session))
                throw new InvalidDataException("The multiplayer turn connection could not be verified.");
            return props;
        }

        private void RemoveFiles()
        {
            foreach (string name in assets) RemoveFile(name);
            foreach (string name in new[] { "ready.tmp", "ready", "detached" }) RemoveFile(name);
            // Only remove our unique directory once empty.
            try { Directory.Delete(directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void RemoveFile(string name)
        {
            try { File.Delete(Path.Combine(directory, name)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void GameExited(object sender, EventArgs args)
        {
            lock (lifecycle)
            {
                RemoveFiles();
                ReleaseProcessMonitor();
            }
        }

        private void ReleaseProcessMonitor()
        {
            if (startingGame == null) return;
            startingGame.Exited -= GameExited;
            startingGame.Dispose();
            startingGame = null;
        }

        public void Dispose()
        {
            lock (lifecycle)
            {
                if (disposed) return;
                disposed = true;
                if (sessionLease != null) sessionLease.Dispose();
                if (startingGame != null && !startingGame.HasExited && !File.Exists(Path.Combine(directory, "ready")))
                {
                    // The engine may still need its startup script. Its initialization
                    // checks this marker; if the process exits early our exit hook cleans up.
                    try { File.WriteAllText(Path.Combine(directory, "detached"), session); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    if (!File.Exists(Path.Combine(directory, "ready"))) return;
                }
                ReleaseProcessMonitor();
                RemoveFiles();
            }
        }
    }
}
