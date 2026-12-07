using System;
using System.IO;
using System.Text;

namespace YomiPractice
{
    internal static class CombatFrame
    {
        internal const string Action = "combat";
        internal const int MaxBytes = 4096;
        // The stock animation preview can include a base64 PNG up to 96 KiB before JSON encoding.
        internal const int MaxReplyBytes = 256 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static string Encode(string json)
        {
            if (String.IsNullOrWhiteSpace(json) || Utf8.GetByteCount(json) > MaxBytes)
                throw new InvalidDataException("Send one HUSTLE combat request of up to 4 KiB.");
            return Convert.ToBase64String(Utf8.GetBytes(json));
        }

        internal static void Validate(string encoded)
        {
            if (String.IsNullOrEmpty(encoded) || encoded.Length > (MaxBytes + 2) / 3 * 4)
                throw new InvalidDataException("The HUSTLE combat request exceeds its size limit.");
            var bytes = Convert.FromBase64String(encoded);
            if (bytes.Length > MaxBytes || Convert.ToBase64String(bytes) != encoded)
                throw new InvalidDataException("Invalid HUSTLE combat request encoding.");
            string text = Utf8.GetString(bytes).Trim();
            if (text.Length < 2 || text[0] != '{' || text[text.Length - 1] != '}')
                throw new InvalidDataException("Expected a JSON object for the HUSTLE combat request.");
        }
    }
}
