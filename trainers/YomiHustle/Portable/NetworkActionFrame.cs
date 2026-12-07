using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace YomiPractice
{
    // Godot 3 marshalled arrays. A generic frame carries [rpcName, ...arguments].
    // The original send_action protocol retains its exact four-value frame.
    internal static class NetworkActionFrame
    {
        public const string Local = "mp-send-action";
        public const string Outbound = "mp-send-action-outbound";
        public const string RpcLocal = "mp-rpc-local", RpcOutbound = "mp-rpc-outbound";
        public const string CatalogFile = "HustleNetworkMethods.json";
        public const int MaxBytes = 16384, MaxText = (MaxBytes + 2) / 3 * 4, MaxDepth = 16, MaxNodes = 1024;
        public const int MaxLockReplyBytes = 64 * 1024;
        private const int Wide = 0x10000;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static bool IsAction(string command) { return command == Local || command == Outbound || command == RpcLocal || command == RpcOutbound; }

        [DataContract]
        private sealed class Catalog
        {
            public Catalog() { Methods = new Entry[0]; }
            [DataMember(Name="methods")] public Entry[] Methods { get; set; }
        }

        [DataContract]
        private sealed class Entry
        {
            public Entry() { Owner = Name = Mode = String.Empty; }
            [DataMember(Name="owner")] public string Owner { get; set; }
            [DataMember(Name="name")] public string Name { get; set; }
            [DataMember(Name="rpcMode")] public string Mode { get; set; }
            [DataMember(Name="minArgs")] public int Min { get; set; }
            [DataMember(Name="maxArgs")] public int Max { get; set; }
        }

        private static readonly Lazy<Dictionary<string, Entry>> Declared = new Lazy<Dictionary<string, Entry>>(ReadCatalog);

        private static Dictionary<string, Entry> ReadCatalog()
        {
            using (var stream = typeof(NetworkActionFrame).Assembly.GetManifestResourceStream(CatalogFile))
            {
                if (stream == null) throw new InvalidDataException("The HUSTLE RPC catalog is missing.");
                var data = new DataContractJsonSerializer(typeof(Catalog)).ReadObject(stream) as Catalog;
                if (data == null || data.Methods == null) throw new InvalidDataException("Invalid HUSTLE RPC catalog.");
                var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
                foreach (var row in data.Methods)
                    if (row.Owner == "Network" && (row.Mode == "remote" || row.Mode == "remotesync")) result.Add(row.Name, row);
                return result;
            }
        }

        public static void ValidateMethod(string method, int count)
        {
            if (String.IsNullOrEmpty(method) || !Declared.Value.ContainsKey(method))
                throw new InvalidDataException("The stock HUSTLE Network does not declare this RPC: " + method);
            var entry = Declared.Value[method];
            if (count < entry.Min || count > entry.Max)
                throw new InvalidDataException("Network." + method + " expects " + (entry.Min == entry.Max ? entry.Max.ToString() : entry.Min + " to " + entry.Max) + " arguments.");
        }

        public static void Validate(string encoded, string command = Local)
        {
            if (String.IsNullOrEmpty(encoded) || encoded.Length > MaxText) throw new InvalidDataException("The HUSTLE action payload exceeds its limit.");
            byte[] bytes = Convert.FromBase64String(encoded);
            if (bytes.Length > MaxBytes || bytes.Length % 4 != 0 || Convert.ToBase64String(bytes) != encoded)
                throw new InvalidDataException("Invalid HUSTLE action frame.");
            using (var input = new BinaryReader(new MemoryStream(bytes, false)))
            {
                if (input.ReadInt32() != 19) throw new InvalidDataException("Expected a HUSTLE argument array.");
                int count = input.ReadInt32();
                if (command == RpcLocal || command == RpcOutbound)
                {
                    if (count < 1 || input.ReadInt32() != 4) throw new InvalidDataException("Expected a HUSTLE RPC name before its arguments.");
                    string method = ReadText(input);
                    ValidateMethod(method, count - 1);
                    if (method == "send_action") throw new InvalidDataException("Use the dedicated send_action frame.");
                    int items = 2; // argument array and method name
                    for (int i = 1; i < count; i++) ReadNode(input, 1, ref items, true);
                    if (input.BaseStream.Position != input.BaseStream.Length) throw new InvalidDataException("Unexpected data after the HUSTLE RPC.");
                    return;
                }
                if (count != 4 || input.ReadInt32() != 4)
                    throw new InvalidDataException("A HUSTLE action requires four arguments and a string move name.");
                string name = ReadText(input);
                if (String.IsNullOrWhiteSpace(name)) throw new InvalidDataException("The action needs a nonempty move name.");
                int nodes = 3; // Envelope, move name and player ID.
                ReadNode(input, 1, ref nodes);
                ReadNode(input, 1, ref nodes);
                int kind = input.ReadInt32();
                long player = kind == 2 ? input.ReadInt32() : kind == (2 | Wide) ? input.ReadInt64() : 0;
                if (player != 1 && player != 2) throw new InvalidDataException("The player_id must be integer seat 1 or 2.");
                if (input.BaseStream.Position != input.BaseStream.Length) throw new InvalidDataException("Unexpected data after the HUSTLE action.");
            }
        }

        private static void ReadNode(BinaryReader input, int depth, ref int nodes, bool allowIntegerKeys = false)
        {
            if (depth > MaxDepth || ++nodes > MaxNodes) throw new InvalidDataException("The HUSTLE action payload is too complex.");
            int kind = input.ReadInt32();
            switch (kind)
            {
                case 0: return;
                case 1:
                    uint flag = input.ReadUInt32();
                    if (flag > 1) throw new InvalidDataException("Invalid boolean in HUSTLE action.");
                    return;
                case 2: input.ReadInt32(); return;
                case 2 | Wide: input.ReadInt64(); return;
                case 3: case 3 | Wide:
                    double number = kind == 3 ? input.ReadSingle() : input.ReadDouble();
                    if (Double.IsNaN(number) || Double.IsInfinity(number)) throw new InvalidDataException("Use finite numbers in a HUSTLE action.");
                    return;
                case 4: ReadText(input); return;
                case 18: case 19:
                    int count = input.ReadInt32();
                    bool dictionary = kind == 18;
                    if (count < 0 || count > (MaxNodes - nodes) / (dictionary ? 2 : 1))
                        throw new InvalidDataException("The HUSTLE action contains too many entries.");
                    var keys = dictionary ? new HashSet<object>() : null;
                    for (int i = 0; i < count; i++)
                    {
                        if (keys != null)
                        {
                            int type = input.ReadInt32();
                            object key;
                            if (type == 4) key = ReadText(input);
                            else if (allowIntegerKeys && type == 2) key = (long)input.ReadInt32();
                            else if (allowIntegerKeys && type == (2 | Wide)) key = input.ReadInt64();
                            else throw new InvalidDataException("Unsupported HUSTLE dictionary key.");
                            if (++nodes > MaxNodes || !keys.Add(key)) throw new InvalidDataException("HUSTLE dictionaries need unique keys.");
                        }
                        ReadNode(input, depth + 1, ref nodes, allowIntegerKeys);
                    }
                    return;
                default: throw new InvalidDataException("Unsupported Variant in a HUSTLE action.");
            }
        }

        private static string ReadText(BinaryReader input)
        {
            int length = input.ReadInt32();
            if (length < 0 || length > input.BaseStream.Length - input.BaseStream.Position)
                throw new InvalidDataException("Invalid string length in a HUSTLE action.");
            string value = Utf8.GetString(input.ReadBytes(length));
            for (int i = 0; i < ((-length) & 3); i++)
                if (input.ReadByte() != 0) throw new InvalidDataException("Invalid HUSTLE action string padding.");
            return value;
        }
    }
}
