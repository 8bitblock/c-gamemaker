using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace JohnGleep.Maker
{
    internal static class Program
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const string SourceFile = "trainer-source.txt";

        [STAThread]
        private static int Main(string[] args)
        {
            bool prepare = args.Length == 3 && args[0] == "--prepare";
            bool test = args.Length == 2 && args[0] == "--test-session";
            string log = Path.Combine(Path.GetTempPath(), "JohnGleep-trainer-launch.log");
            try
            {
                if (prepare)
                {
                    string source = Path.GetFullPath(args[1]), folder = Path.GetFullPath(args[2]);
                    GamePack.Prepare(source, folder, ReadScript());
                    File.WriteAllText(Path.Combine(folder, SourceFile), source, Utf8);
                    return 0;
                }
                if (!test && args.Length != 1) throw new ArgumentException("Launch JOHN GLEEP from this trainer's Launch game button.");
                string requested = Path.GetFullPath(args[test ? 1 : 0]);
                string cache = Path.GetDirectoryName(requested);
                log = Path.Combine(cache, "trainer-launch.log");
                if (!File.Exists(Path.Combine(cache, SourceFile)))
                    throw new InvalidOperationException("This trainer needs its prepared JOHN GLEEP session. Follow the README's Local session setup: prepare the game copy before installing it in Maker.");
                string original = File.ReadAllText(Path.Combine(cache, SourceFile), Utf8).Trim();
                using (var user = WindowsIdentity.GetCurrent())
                using (var mutex = new Mutex(false, "Local\\TrainerStudio.JohnGleep." + user.User.Value))
                {
                    bool held;
                    try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                    if (!held) throw new InvalidOperationException("A JOHN GLEEP trainer session is already open. Attach to that session.");
                    try
                    {
                        if (!test) RequireClosedGame();
                        string executable = GamePack.Prepare(original, cache, ReadScript());
                        if (!string.Equals(executable, requested, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The saved trainer target differs from the prepared game copy.");
                        Run(executable, original, user.User, test);
                    }
                    finally { mutex.ReleaseMutex(); }
                }
                return 0;
            }
            catch (Exception error)
            {
                try { File.WriteAllText(log, DateTime.UtcNow.ToString("O") + "\n" + error, Utf8); } catch { }
                if (!prepare && !test) MessageBox.Show(error.GetBaseException().Message, "JOHN GLEEP trainer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 1;
            }
        }

        private static string ReadScript()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("trainer_tree.gd"))
            using (var reader = new StreamReader(stream, Utf8)) return reader.ReadToEnd();
        }

        private static void RequireClosedGame()
        {
            var processes = Process.GetProcessesByName("JohnGleep");
            try
            {
                if (processes.Length != 0) throw new InvalidOperationException("Close the running JOHN GLEEP game, then use Launch game here. Trainer controls work in the session started by this trainer.");
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        private static void Run(string executable, string original, SecurityIdentifier user, bool test)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var random = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
            string nonce = BitConverter.ToString(random).Replace("-", "");
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string directory = Path.GetDirectoryName(executable);
            var start = new ProcessStartInfo(executable, test ? "--headless --dev-console" : "--dev-console")
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = test, RedirectStandardError = test
            };
            start.EnvironmentVariables["TRAINER_STUDIO_JOHN_GLEEP_PACK"] = Path.ChangeExtension(original, ".pck");
            start.EnvironmentVariables["TS_JG_PORT"] = port.ToString(CultureInfo.InvariantCulture);
            start.EnvironmentVariables["TS_JG_TOKEN"] = nonce;
            start.EnvironmentVariables["SteamAppId"] = "4739500";
            start.EnvironmentVariables["SteamGameId"] = "4739500";
            if (test)
            {
                string isolated = Path.Combine(directory, "test-user");
                Directory.CreateDirectory(isolated);
                start.EnvironmentVariables["APPDATA"] = isolated;
                start.EnvironmentVariables["LOCALAPPDATA"] = isolated;
            }
            try
            {
                using (var game = Process.Start(start))
                using (var lifetime = new CancellationTokenSource())
                {
                    if (test)
                    {
                        game.OutputDataReceived += (sender, args) => AppendLog(directory, "test-game.stdout.log", args.Data);
                        game.ErrorDataReceived += (sender, args) => AppendLog(directory, "test-game.stderr.log", args.Data);
                        game.BeginOutputReadLine(); game.BeginErrorReadLine();
                        File.WriteAllText(Path.Combine(directory, "test-game.pid"), game.Id.ToString(CultureInfo.InvariantCulture));
                    }
                    game.Exited += (sender, args) => lifetime.Cancel();
                    game.EnableRaisingEvents = true;
                    if (game.HasExited) lifetime.Cancel();
                    using (var connection = AcceptGame(listener, game, port, nonce))
                    {
                        listener.Stop();
                        connection.ReceiveTimeout = 5000;
                        connection.SendTimeout = 5000;
                        Serve(game, connection.GetStream(), user, lifetime).GetAwaiter().GetResult();
                    }
                }
            }
            finally { listener.Stop(); }
        }

        private static void AppendLog(string directory, string name, string text)
        {
            if (text != null) try { File.AppendAllText(Path.Combine(directory, name), text + Environment.NewLine); } catch { }
        }

        private static TcpClient AcceptGame(TcpListener listener, Process game, int port, string nonce)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(45))
            {
                if (game.HasExited) throw new InvalidOperationException("JOHN GLEEP closed during startup. Check trainer-launch.log and start Steam before trying again.");
                if (!listener.Pending()) { Thread.Sleep(30); continue; }
                var client = listener.AcceptTcpClient();
                try
                {
                    int peerPort = ((IPEndPoint)client.Client.RemoteEndPoint).Port;
                    if (!IsGameConnection(game.Id, peerPort, port)) { client.Close(); continue; }
                    client.ReceiveTimeout = 5000;
                    if (ReadLine(client.GetStream(), 512) != "TSJG1 hello " + nonce)
                        throw new InvalidDataException("JOHN GLEEP session authentication failed.");
                    return client;
                }
                catch { client.Close(); throw; }
            }
            throw new TimeoutException("The game did not start its trainer connection within 45 seconds. Close the game and use Launch game again.");
        }

        private static async Task Serve(Process game, NetworkStream gameStream, SecurityIdentifier user, CancellationTokenSource lifetime)
        {
            string name = string.Format(CultureInfo.InvariantCulture, "TrainerStudio.JohnGleep.{0}.{1}", game.Id, game.StartTime.ToUniversalTime().Ticks);
            var security = new PipeSecurity();
            security.SetOwner(user); security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            while (!lifetime.IsCancellationRequested)
            {
                using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 16384, security))
                using (lifetime.Token.Register(pipe.Dispose))
                {
                    try
                    {
                        await Task.Factory.FromAsync(pipe.BeginWaitForConnection, pipe.EndWaitForConnection, null).ConfigureAwait(false);
                        string request;
                        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                        using (deadline.Token.Register(pipe.Dispose))
                        {
                            deadline.CancelAfter(5000);
                            request = await ReadLineAsync(pipe, 512, deadline.Token).ConfigureAwait(false);
                        }
                        string reply;
                        try { Validate(request); }
                        catch (Exception error)
                        {
                            reply = Error(error.Message);
                            await WriteReply(pipe, reply, lifetime.Token).ConfigureAwait(false);
                            continue;
                        }
                        // Never retry an unconfirmed write; dropping the game socket restores session toggles.
                        try
                        {
                            byte[] bytes = Encoding.ASCII.GetBytes(request + "\n");
                            gameStream.Write(bytes, 0, bytes.Length);
                            reply = ReadLine(gameStream, 11000);
                            ValidateReply(reply);
                        }
                        catch (Exception error)
                        {
                            gameStream.Close();
                            try
                            {
                                await WriteReply(pipe, Error("The game did not confirm this action. The trainer session has ended; close the game and launch again. " + error.Message), lifetime.Token).ConfigureAwait(false);
                            }
                            finally { lifetime.Cancel(); }
                            return;
                        }
                        await WriteReply(pipe, reply, lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (ObjectDisposedException) { }
                    catch (IOException) { }
                }
            }
        }

        private static void Validate(string request)
        {
            string[] parts = request.Split(' ');
            int amount;
            if (parts.Length != 3 || parts[0] != "TSJG1" || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out amount))
                throw new InvalidDataException("Invalid JOHN GLEEP command.");
            switch (parts[1])
            {
                case "status": case "invuln-on": case "invuln-off": if (amount == 0) return; break;
                case "speed": if (amount >= 10 && amount <= 300) return; break;
                case "credits": if (amount >= 1 && amount <= 1000000) return; break;
                case "peg-coins": if (amount >= 1 && amount <= 10000) return; break;
            }
            throw new InvalidDataException("Unknown action or value outside its allowed range.");
        }

        private static void ValidateReply(string reply)
        {
            string[] parts = reply.Split(new[] { ' ' }, 3);
            if (parts.Length != 3 || parts[0] != "TSJG1" || (parts[1] != "ok" && parts[1] != "error")) throw new InvalidDataException("Invalid game response.");
            byte[] bytes = Convert.FromBase64String(parts[2]);
            if (bytes.Length > 8192) throw new InvalidDataException("Game response too large.");
            Utf8.GetString(bytes);
        }

        private static string Error(string message) => "TSJG1 error " + Convert.ToBase64String(Utf8.GetBytes(message));
        private static async Task WriteReply(Stream stream, string reply, CancellationToken token)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (deadline.Token.Register(stream.Dispose))
            {
                deadline.CancelAfter(5000);
                byte[] bytes = Encoding.ASCII.GetBytes(reply + "\n");
                await stream.WriteAsync(bytes, 0, bytes.Length, deadline.Token).ConfigureAwait(false);
            }
        }
        private static string ReadLine(Stream stream, int limit)
        {
            var bytes = new byte[limit];
            for (int i = 0; i < limit; i++)
            {
                int value = stream.ReadByte();
                if (value < 0) throw new EndOfStreamException("The game session disconnected.");
                if (value == 10) return Encoding.ASCII.GetString(bytes, 0, i);
                if (value < 32 || value > 126) throw new InvalidDataException("Invalid command frame.");
                bytes[i] = (byte)value;
            }
            throw new InvalidDataException("Command frame too large.");
        }
        private static async Task<string> ReadLineAsync(Stream stream, int limit, CancellationToken token)
        {
            var bytes = new byte[limit];
            for (int i = 0; i < limit; i++)
            {
                if (await stream.ReadAsync(bytes, i, 1, token).ConfigureAwait(false) == 0) throw new EndOfStreamException();
                if (bytes[i] == 10) return Encoding.ASCII.GetString(bytes, 0, i);
                if (bytes[i] < 32 || bytes[i] > 126) throw new InvalidDataException("Invalid command frame.");
            }
            throw new InvalidDataException("Command frame too large.");
        }

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);
        private static bool IsGameConnection(int pid, int clientPort, int serverPort)
        {
            byte[] table = null; int size = 0; uint error;
            while ((error = GetExtendedTcpTable(table, ref size, false, 2, 5, 0)) == 122) table = new byte[size];
            if (error != 0 || table == null) throw new IOException("Windows could not verify the local game connection.");
            for (int i = 0, at = 4; i < BitConverter.ToInt32(table, 0); i++, at += 24)
                if (BitConverter.ToInt32(table, at + 20) == pid &&
                    IPAddress.NetworkToHostOrder(BitConverter.ToInt16(table, at + 8)) == unchecked((short)clientPort) &&
                    IPAddress.NetworkToHostOrder(BitConverter.ToInt16(table, at + 16)) == unchecked((short)serverPort)) return true;
            return false;
        }
    }
}
