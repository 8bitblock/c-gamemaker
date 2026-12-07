using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using YomiPractice;

namespace YomiMaker
{
    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBox(IntPtr owner, string text, string caption, uint flags);

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length != 1 || String.IsNullOrWhiteSpace(args[0]) ||
                    !String.Equals(Path.GetFullPath(args[0]), args[0].Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Use Launch game in the HUSTLE Maker project or Trainer Launcher.");
                bool created;
                using (var identity = WindowsIdentity.GetCurrent())
                using (var owner = new Mutex(false, @"Local\TrainerStudio.Yomi.Maker." + identity.User.Value, out created))
                {
                    if (!created) throw new InvalidOperationException("A HUSTLE session is already open. Attach to the running game.");
                    using (var session = PracticeSession.Start(args[0]))
                        SessionServer.Run(session, identity.User);
                }
                return 0;
            }
            catch (Exception error)
            {
                var message = error.GetBaseException().Message;
                if (String.Equals(Environment.GetEnvironmentVariable("TRAINER_STUDIO_HUSTLE_MANAGED_LAUNCH"), "1", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine(message);
                    Console.Error.Flush();
                }
                else MessageBox(IntPtr.Zero, message, "Trainer Studio · HUSTLE", 0x00010010);
                return 1;
            }
        }
    }
}
