using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using YomiPractice;

namespace YomiMaker
{
    internal static class SessionServer
    {
        private const int IoTimeoutMs = 5000;
        private const int CommandTimeoutMs = 12000;

        public static void Run(PracticeSession session, SecurityIdentifier user)
        {
            string name = String.Format(CultureInfo.InvariantCulture, "TrainerStudio.Yomi.{0}.{1}",
                session.GameProcessId, session.GameStartTimeUtcTicks);
            var security = new PipeSecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));

            Application.EnableVisualStyles();
            using (var lifetime = new CancellationTokenSource())
            using (var dispatcher = new Control())
            using (var monitor = new System.Windows.Forms.Timer { Interval = 200 })
            {
                // Keep a dispatcher available even when the user closes the editor.
                dispatcher.CreateControl();
                CombatEditorForm editor = null;
                Action<int> open = delegate(int side)
                {
                    dispatcher.Invoke((Action)delegate
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        if (editor == null || editor.IsDisposed)
                        {
                            editor = new CombatEditorForm(side, delegate(string json)
                            {
                                return session.ExecuteAsync(CombatFrame.Action, 0, 0, CombatFrame.Encode(json)).GetAwaiter().GetResult();
                            });
                            editor.Show();
                        }
                        else
                        {
                            editor.SelectSeat(side);
                            if (editor.WindowState == FormWindowState.Minimized) editor.WindowState = FormWindowState.Normal;
                            editor.Activate();
                        }
                    });
                };
                var server = Task.Run(() => ServeAsync(name, security, session, lifetime, open));
                monitor.Tick += delegate
                {
                    if (server.IsCompleted || !session.IsRunning) lifetime.Cancel();
                    if (lifetime.IsCancellationRequested && server.IsCompleted) Application.ExitThread();
                };
                try
                {
                    monitor.Start();
                    Application.Run();
                }
                finally
                {
                    monitor.Stop();
                    lifetime.Cancel();
                    if (editor != null) editor.Dispose();
                }
                server.GetAwaiter().GetResult();
            }
        }

        private static async Task ServeAsync(string name, PipeSecurity security, PracticeSession session, CancellationTokenSource lifetime, Action<int> openEditor)
        {
            var stop = lifetime.Token;
            while (!stop.IsCancellationRequested)
            {
                using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 1024, 32768, security))
                using (stop.Register(pipe.Dispose))
                {
                    try
                    {
                        await Task.Factory.FromAsync(pipe.BeginWaitForConnection, pipe.EndWaitForConnection, null).ConfigureAwait(false);
                        await HandleAsync(pipe, session, lifetime, openEditor).ConfigureAwait(false);
                    }
                    // A script can be cancelled or exit while connected. The next
                    // control gets its own connection to the same debugger session.
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    catch (OperationCanceledException) { }
                }
            }
        }

        private static async Task HandleAsync(NamedPipeServerStream pipe, PracticeSession session, CancellationTokenSource lifetime, Action<int> openEditor)
        {
            var stop = lifetime.Token;
            byte[] reply;
            bool timedOut = false;
            try
            {
                var command = Command.Parse(await ReadLineAsync(pipe, stop).ConfigureAwait(false));
                Task<string> run = command.Action == "combat-open"
                    ? OpenEditorAsync(openEditor, command.Side)
                    : session.ExecuteAsync(command.Action, command.Side, command.Amount, command.Payload);
                if (await Task.WhenAny(run, Task.Delay(CommandTimeoutMs, stop)).ConfigureAwait(false) != run)
                {
                    // An unconfirmed write must not overlap a retry. Closing this
                    // session releases the debugger and leaves the game running.
                    stop.ThrowIfCancellationRequested();
                    timedOut = true;
                    reply = Command.Reply("error", "HUSTLE did not confirm the command in time. The trainer session ended. Close HUSTLE and use Launch game again.");
                }
                else
                {
                    string result = await run.ConfigureAwait(false);
                    bool lockReport = command.Action == "mp-ready" || command.Action == "mp-read";
                    bool waiting = lockReport && session.IsWaitingForOpponentMove;
                    reply = Command.Reply(waiting ? "waiting" : "ok", result, lockReport, command.Action == CombatFrame.Action);
                }
            }
            catch (Exception error)
            {
                stop.ThrowIfCancellationRequested();
                reply = Command.Reply("error", error.GetBaseException().Message);
            }
            try
            {
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
                using (deadline.Token.Register(pipe.Dispose))
                {
                    deadline.CancelAfter(IoTimeoutMs);
                    await pipe.WriteAsync(reply, 0, reply.Length, deadline.Token).ConfigureAwait(false);
                }
            }
            finally { if (timedOut) lifetime.Cancel(); }
        }

        private static Task<string> OpenEditorAsync(Action<int> openEditor, int side)
        {
            return Task.Run(delegate
            {
                openEditor(side);
                return "Opened the combat editor for P" + side.ToString(CultureInfo.InvariantCulture) + ".";
            });
        }

        private static async Task<string> ReadLineAsync(NamedPipeServerStream pipe, CancellationToken stop)
        {
            var data = new byte[Command.MaxRequestBytes];
            int used = 0;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
            using (deadline.Token.Register(pipe.Dispose))
            {
                deadline.CancelAfter(IoTimeoutMs);
                while (used < data.Length)
                {
                    int read = await pipe.ReadAsync(data, used, data.Length - used, deadline.Token).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("The HUSTLE control request was incomplete.");
                    int newline = Array.IndexOf(data, (byte)'\n', used, read);
                    used += read;
                    if (newline >= 0)
                    {
                        if (newline != used - 1) throw new InvalidDataException("Send one HUSTLE command per connection.");
                        if (newline > 0 && data[newline - 1] == '\r') newline--;
                        return Encoding.ASCII.GetString(data, 0, newline);
                    }
                }
            }
            throw new InvalidDataException("The HUSTLE control request is too large.");
        }
    }
}
