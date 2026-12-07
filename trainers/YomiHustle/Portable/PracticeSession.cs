using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace YomiPractice
{
    internal sealed class PracticeSession : IDisposable
    {
        private readonly Process game;
        private readonly GodotDebugger debugger;
        private readonly FighterControls controls;
        private readonly MultiplayerBridge multiplayer;
        private readonly object commandLock = new object();
        private volatile bool detached;
        private volatile bool waitingForOpponentMove;

        private PracticeSession(Process process, GodotDebugger connection, MultiplayerBridge bridge)
        {
            game = process;
            debugger = connection;
            controls = new FighterControls(connection, bridge);
            multiplayer = bridge;
        }

        public bool IsWaitingForOpponentMove { get { return waitingForOpponentMove; } }
        internal int GameProcessId { get { return game.Id; } }
        internal long GameStartTimeUtcTicks { get { return game.StartTime.ToUniversalTime().Ticks; } }

        public bool IsRunning
        {
            get { return !detached && debugger.IsConnected && !game.HasExited; }
        }

        public static PracticeSession Start(string exe)
        {
            exe = Path.GetFullPath(exe);
            if (!String.Equals(Path.GetFileName(exe), "YourOnlyMoveIsHUSTLE.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose YourOnlyMoveIsHUSTLE.exe in the Steam game folder.");
            VerifyFile(exe, "9cb277ae5c9d1c89058426270cdc0c58e22a4d9b148ac3aebf1fe20b50a62bfd");
            VerifyFile(Path.ChangeExtension(exe, ".pck"), "9466f7e4fefb3232ce99847df2d096e28dc14dcaf963ea9b111b935516bbf566");
            var running = Process.GetProcessesByName("YourOnlyMoveIsHUSTLE");
            try
            {
                if (running.Length != 0)
                    throw new InvalidOperationException("Close the running copy of HUSTLE, then launch a practice session here.");
            }
            finally { foreach (var other in running) other.Dispose(); }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            Process child = null;
            MultiplayerBridge bridge = null;
            try
            {
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var start = new ProcessStartInfo(exe, "--remote-debug 127.0.0.1:" + port)
                {
                    WorkingDirectory = Path.GetDirectoryName(exe),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.EnvironmentVariables["SteamAppId"] = "2212330";
                start.EnvironmentVariables["SteamGameId"] = "2212330";
                bridge = MultiplayerBridge.Prepare(start);
                child = Process.Start(start);
                bridge.BindProcess(child);
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < TimeSpan.FromSeconds(25))
                {
                    if (child.HasExited)
                        throw new InvalidOperationException("HUSTLE closed during startup. Open Steam and try launching practice again.");
                    if (!listener.Pending()) { Thread.Sleep(40); continue; }
                    var client = listener.AcceptTcpClient();
                    try
                    {
                        var peer = (IPEndPoint)client.Client.RemoteEndPoint;
                        if (IsGameConnection(child.Id, peer.Port, port))
                        {
                            var connection = new GodotDebugger(client);
                            try
                            {
                                bridge.WaitUntilReady();
                                bridge.VerifyDebugger(connection);
                            }
                            catch { connection.Dispose(); throw; }
                            var session = new PracticeSession(child, connection, bridge);
                            child = null;
                            bridge = null;
                            return session;
                        }
                    }
                    catch { client.Close(); throw; }
                    client.Close();
                }
                throw new TimeoutException("The game did not connect to the trainer. Close HUSTLE and try again with Steam open.");
            }
            finally
            {
                listener.Stop();
                if (bridge != null) bridge.Dispose();
                if (child != null) child.Dispose();
            }
        }

        private static void VerifyFile(string path, string expectedHash)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Missing game file: " + path);
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create())
            {
                string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
                if (!String.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unsupported game build. This trainer supports the Windows Steam build 23959498. File checked: " + Path.GetFileName(path));
            }
        }

        // Match both ends of the TCP connection to the child that we actually started.
        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);

        private static bool IsGameConnection(int pid, int clientPort, int serverPort)
        {
            byte[] table = null;
            int size = 0;
            uint error;
            while ((error = GetExtendedTcpTable(table, ref size, false, 2, 5, 0)) == 122)
                table = new byte[size];
            if (error != 0 || table == null) throw new IOException("Windows could not verify the local game connection.");
            int rows = BitConverter.ToInt32(table, 0);
            for (int i = 0, at = 4; i < rows; i++, at += 24)
            {
                if (BitConverter.ToInt32(table, at + 20) == pid &&
                    IPAddress.NetworkToHostOrder(BitConverter.ToInt16(table, at + 8)) == unchecked((short)clientPort) &&
                    IPAddress.NetworkToHostOrder(BitConverter.ToInt16(table, at + 16)) == unchecked((short)serverPort))
                    return true;
            }
            return false;
        }

        public Task<string> ExecuteAsync(string action, int side, int amount, string payload = null)
        {
            return Task.Run(delegate
            {
                lock (commandLock)
                {
                    if (!IsRunning) throw new InvalidOperationException("The practice session has ended.");
                    if (action == CombatFrame.Action || NetworkActionFrame.IsAction(action))
                    {
                        bool ignored;
                        return multiplayer.Execute(debugger, action, out ignored, payload);
                    }
                    if (action == "mp-ready" || action == "mp-read")
                    {
                        waitingForOpponentMove = false;
                        bool waiting;
                        string result = multiplayer.Execute(debugger, action, out waiting);
                        waitingForOpponentMove = waiting;
                        return result;
                    }
                    return multiplayer.TryMultiplayerFighter(debugger, action, side, amount) ?? controls.Execute(action, side, amount);
                }
            });
        }

        public void Dispose()
        {
            if (detached) return;
            detached = true;
            waitingForOpponentMove = false;
            debugger.Dispose();
            multiplayer.Dispose();
            game.Dispose();
        }
    }
}
