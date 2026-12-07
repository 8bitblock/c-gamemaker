using System;
using System.Globalization;
using System.IO;
using System.Text;
using YomiPractice;

[assembly: System.Reflection.AssemblyMetadata("YomiHustle.NetworkActions", "2")]
[assembly: System.Reflection.AssemblyMetadata("YomiHustle.CombatEditor", "1")]

namespace YomiMaker
{
    internal sealed class Command
    {
        public const int MaxRequestBytes = NetworkActionFrame.MaxText + 40;
        private const int MaxResultBytes = 16 * 1024;
        public string Action { get; private set; }
        public int Side { get; private set; }
        public int Amount { get; private set; }
        public string Payload { get; private set; }

        internal static Command Parse(string line)
        {
            if (line.Length >= MaxRequestBytes) throw new InvalidDataException("The HUSTLE request exceeds its size limit.");
            var parts = line.Split(' ');
            if (parts.Length == 3 && parts[0] == "TSY2" && parts[1] == CombatFrame.Action)
            {
                CombatFrame.Validate(parts[2]);
                return new Command { Action = parts[1], Payload = parts[2] };
            }
            if (parts.Length == 3 && parts[0] == "TSY2" && NetworkActionFrame.IsAction(parts[1]))
            {
                NetworkActionFrame.Validate(parts[2], parts[1]);
                return new Command { Action = parts[1], Payload = parts[2] };
            }
            int side, amount;
            if (parts.Length != 4 || parts[0] != "TSY2" ||
                !Int32.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out side) ||
                !Int32.TryParse(parts[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out amount))
                throw new InvalidDataException("Invalid HUSTLE control request.");
            switch (parts[1])
            {
                case "mp-ready": case "mp-read":
                    if (side != 0) throw new InvalidDataException("The multiplayer seat is detected by the game.");
                    break;
                case "combat-open": case "inspect": case "turn": case "health": case "super":
                case "burst": case "air": case "cancels": case "option": case "resources":
                case "burst-meter": case "free-cancels": case "di": case "parry":
                    if (side != 1 && side != 2) throw new InvalidDataException("Select P1 or P2.");
                    break;
                default: throw new InvalidDataException("Unknown HUSTLE control.");
            }
            return new Command { Action = parts[1], Side = side, Amount = amount };
        }

        internal static byte[] Reply(string state, string message, bool lockReport = false, bool combatReport = false)
        {
            int maxBytes = combatReport ? CombatFrame.MaxReplyBytes : lockReport ? NetworkActionFrame.MaxLockReplyBytes : MaxResultBytes;
            if (Encoding.UTF8.GetByteCount(message) > maxBytes)
            {
                if (lockReport && state == "ok")
                {
                    // The readable lock summary precedes the raw fields. Preserve it even for an unusually large move.
                    const string notice = "\nRemaining submitted detail exceeds the 64 KiB lock report limit.";
                    int room = maxBytes - Encoding.UTF8.GetByteCount(notice);
                    var chars = message.ToCharArray(0, Math.Min(room, message.Length));
                    var prefix = new byte[room];
                    int charsUsed, bytesUsed;
                    bool completed;
                    Encoding.UTF8.GetEncoder().Convert(chars, 0, chars.Length, prefix, 0, room, false, out charsUsed, out bytesUsed, out completed);
                    message = Encoding.UTF8.GetString(prefix, 0, bytesUsed) + notice;
                }
                else
                {
                    state = "error";
                    message = "HUSTLE returned too much data for one control result.";
                }
            }
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(message));
            return Encoding.ASCII.GetBytes("TSY2 " + state + " " + encoded + "\n");
        }
    }
}
