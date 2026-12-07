using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace YomiPractice
{
    // The Godot 3 debugger sends each Variant as its own length-prefixed packet.
    // Replies consist of a message name, argument count, and that many packets.
    internal sealed class GodotDebugger : IDisposable
    {
        private const int MaxPacket = 8 * 1024 * 1024;
        private const int TimeoutMs = 5000;
        private const int BatchSize = 32;

        private readonly TcpClient client;
        private readonly NetworkStream stream;
        private readonly object commands = new object();
        private readonly object state = new object();
        private Pending pending;
        private IOException disconnected;
        private int anchor;

        private sealed class Pending
        {
            internal readonly HashSet<int> Requested;
            internal readonly Dictionary<int, IDictionary<string, object>> Found =
                new Dictionary<int, IDictionary<string, object>>();
            internal readonly int FenceId;

            internal Pending(IEnumerable<int> ids, int fenceId)
            {
                Requested = new HashSet<int>(ids);
                FenceId = fenceId;
            }
        }

        public GodotDebugger(TcpClient client)
        {
            if (client == null) throw new ArgumentNullException("client");
            var peer = client.Client.RemoteEndPoint as IPEndPoint;
            if (peer == null || !IPAddress.IsLoopback(peer.Address))
                throw new ArgumentException("The HUSTLE debugger must be connected over loopback.", "client");
            this.client = client;
            client.NoDelay = true;
            client.SendTimeout = TimeoutMs;
            stream = client.GetStream();
            new Thread(ReadLoop) { IsBackground = true, Name = "HUSTLE debugger reader" }.Start();
        }

        public bool IsConnected { get { lock (state) return disconnected == null; } }

        // The session has already checked this object's process-specific stamp.
        // Its owner retains the endpoint across match changes for every batch.
        internal void UseVerifiedFence(int persistentId)
        {
            if (persistentId <= 0) throw new ArgumentOutOfRangeException("persistentId");
            lock (state)
            {
                CheckConnected();
                anchor = persistentId;
            }
        }

        public IDictionary<string, object> Inspect(int id)
        {
            IDictionary<string, object> properties;
            return InspectMany(new[] { id }).TryGetValue(id, out properties) ? properties : null;
        }

        public IDictionary<int, IDictionary<string, object>> InspectMany(IEnumerable<int> ids)
        {
            if (ids == null) throw new ArgumentNullException("ids");
            var found = new Dictionary<int, IDictionary<string, object>>();
            var unique = new HashSet<int>();
            var group = new List<int>(BatchSize);
            lock (commands)
            {
                foreach (int id in ids)
                {
                    if (id <= 0) throw new ArgumentOutOfRangeException("ids");
                    if (!unique.Add(id)) continue;
                    group.Add(id);
                    if (group.Count == BatchSize)
                    {
                        ReadGroup(group, found);
                        group.Clear();
                    }
                }
                if (group.Count > 0) ReadGroup(group, found);
            }
            return found;
        }

        private void ReadGroup(List<int> ids, Dictionary<int, IDictionary<string, object>> found)
        {
            Pending batch;
            lock (state)
            {
                CheckConnected();
                batch = new Pending(ids, anchor);
                pending = batch;
            }
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                foreach (int id in ids)
                    if (id != batch.FenceId) WriteCommand(writer, "inspect_object", id);
                // Missing IDs receive no reply. End the batch with a known persistent object
                // once one has been verified. During discovery a stock GPU query supplies the fence.
                if (batch.FenceId != 0) WriteCommand(writer, "inspect_object", batch.FenceId);
                else WriteCommand(writer, "request_video_mem");
                Send(buffer.ToArray());
            }
            var timer = Stopwatch.StartNew();
            lock (state)
            {
                while (pending == batch && disconnected == null)
                {
                    int remaining = TimeoutMs - (int)timer.ElapsedMilliseconds;
                    if (remaining <= 0)
                    {
                        // Closing on timeout prevents a late reply satisfying a subsequent batch.
                        Fail(new IOException("HUSTLE did not answer the practice trainer in time."));
                        break;
                    }
                    Monitor.Wait(state, remaining);
                }
                CheckConnected();
                foreach (var result in batch.Found) found[result.Key] = result.Value;
            }
        }

        // The following Inspect is processed after this write on the same TCP stream.
        public void Set(int id, string property, object value)
        {
            if (string.IsNullOrEmpty(property)) throw new ArgumentException("Choose a fighter property.", "property");
            SetMany(id, new Dictionary<string, object> { { property, value } });
        }

        public void SetMany(int id, IDictionary<string, object> edits)
        {
            if (id <= 0) throw new ArgumentOutOfRangeException("id");
            if (edits == null) throw new ArgumentNullException("edits");
            lock (commands)
            {
                lock (state) CheckConnected();
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer))
                {
                    foreach (var edit in edits)
                    {
                        if (string.IsNullOrEmpty(edit.Key)) throw new ArgumentException("Choose a fighter property.", "edits");
                        WriteCommand(writer, "set_object_property", id, edit.Key, edit.Value);
                    }
                    if (buffer.Length > 0) Send(buffer.ToArray());
                }
            }
        }

        private void Send(byte[] bytes)
        {
            try { stream.Write(bytes, 0, bytes.Length); }
            catch (Exception ex)
            {
                Fail(new IOException("The connection to HUSTLE closed during a practice command.", ex));
                lock (state) CheckConnected();
            }
        }

        private void CheckConnected()
        {
            if (disconnected != null) throw disconnected;
        }

        private void ReadLoop()
        {
            try
            {
                using (var reader = new BinaryReader(new BufferedStream(stream, 32768)))
                {
                    var scratch = new byte[4096];
                    while (true)
                    {
                        string name = Packet(reader) as string;
                        long count = Integer(Packet(reader));
                        if (name == null || count < 0 || count > 1024 * 1024)
                            throw new InvalidDataException("Invalid HUSTLE debugger message.");
                        if (name == "message:inspect_object" && count == 3)
                        {
                            int id = checked((int)Integer(Packet(reader)));
                            string type = Packet(reader) as string;
                            object[] rows = Packet(reader) as object[];
                            if (type == null || rows == null)
                                throw new InvalidDataException("HUSTLE returned invalid object data.");
                            var properties = new Dictionary<string, object>(StringComparer.Ordinal);
                            foreach (object row in rows)
                            {
                                var cells = row as object[];
                                if (cells == null || cells.Length != 6 || !(cells[0] is string))
                                    throw new InvalidDataException("HUSTLE returned an invalid property.");
                                properties[(string)cells[0]] = cells[5];
                            }
                            lock (state)
                            {
                                if (pending == null) continue;
                                if (pending.Requested.Contains(id)) pending.Found[id] = properties;
                                object path, script;
                                if (anchor == 0 && type == "Node" && properties.TryGetValue("Node/path", out path)
                                    && (path as string) == "/root/Global" && properties.TryGetValue("script", out script)
                                    && (script as string) == "res://Global.gd") anchor = id;
                                if (id == pending.FenceId) EndBatch();
                            }
                        }
                        else
                        {
                            for (long i = 0; i < count; ++i) SkipPacket(reader, scratch);
                            if (name == "message:video_mem")
                            {
                                lock (state)
                                {
                                    if (pending != null && pending.FenceId == 0) EndBatch();
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Fail(new IOException("The HUSTLE debugger connection ended.", ex));
            }
        }

        // Caller holds state. All responses preceding this one have been consumed in order.
        private void EndBatch()
        {
            pending = null;
            Monitor.PulseAll(state);
        }

        private static int Length(BinaryReader reader)
        {
            int len = reader.ReadInt32();
            if (len < 4 || len > MaxPacket || (len & 3) != 0)
                throw new InvalidDataException("Invalid HUSTLE packet length.");
            return len;
        }

        private static void SkipPacket(BinaryReader reader, byte[] scratch)
        {
            int left = Length(reader);
            while (left > 0)
            {
                int n = reader.Read(scratch, 0, Math.Min(left, scratch.Length));
                if (n == 0) throw new EndOfStreamException();
                left -= n;
            }
        }

        private static object Packet(BinaryReader reader)
        {
            int length = Length(reader);
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            using (var input = new BinaryReader(new MemoryStream(bytes, false)))
            {
                object result = Variant(input, 0);
                if (input.BaseStream.Position != length) throw new InvalidDataException("Incomplete HUSTLE variant.");
                return result;
            }
        }

        private static long Integer(object value)
        {
            if (!(value is long)) throw new InvalidDataException("Expected an integer in the HUSTLE reply.");
            return (long)value;
        }

        private static int Count(BinaryReader input, uint count, int minimumWidth)
        {
            long bytesLeft = input.BaseStream.Length - input.BaseStream.Position;
            if (count > bytesLeft / minimumWidth)
                throw new InvalidDataException("Invalid HUSTLE variant length.");
            return (int)count;
        }

        private static string ReadText(BinaryReader input)
        {
            int bytes = Count(input, input.ReadUInt32(), 1);
            string text = Encoding.UTF8.GetString(input.ReadBytes(bytes));
            int padding = (-bytes) & 3;
            if (input.ReadBytes(padding).Length != padding) throw new EndOfStreamException();
            return text;
        }

        private static string ReadPath(BinaryReader input)
        {
            uint count = input.ReadUInt32();
            if ((count & 0x80000000u) == 0) throw new InvalidDataException("Invalid HUSTLE node path.");
            int names = Count(input, count & 0x7fffffffu, 4);
            uint subCount = input.ReadUInt32();
            uint flags = input.ReadUInt32();
            int subnames = Count(input, checked(subCount + ((flags & 2) != 0 ? 1u : 0u)), 4);
            if ((long)names + subnames > (input.BaseStream.Length - input.BaseStream.Position) / 4)
                throw new InvalidDataException("Invalid HUSTLE node path length.");
            var path = new StringBuilder();
            if ((flags & 1) != 0) path.Append('/');
            for (int i = 0; i < names; i++)
            {
                if (i > 0) path.Append('/');
                path.Append(ReadText(input));
            }
            for (int i = 0; i < subnames; i++) path.Append(':').Append(ReadText(input));
            return path.ToString();
        }

        private static float[] Floats(BinaryReader input, int count)
        {
            Count(input, (uint)count, 4);
            var values = new float[count];
            for (int i = 0; i < count; ++i) values[i] = input.ReadSingle();
            return values;
        }

        private static object Variant(BinaryReader input, int depth)
        {
            if (depth > 64) throw new InvalidDataException("HUSTLE variant nesting is too deep.");
            uint kind = input.ReadUInt32();
            bool wide = (kind & 0x10000) != 0;
            switch (kind & 255)
            {
                case 0: return null;
                case 1: return input.ReadUInt32() != 0;
                case 2: return wide ? input.ReadInt64() : (long)input.ReadInt32();
                case 3: return wide ? input.ReadDouble() : (double)input.ReadSingle();
                case 4: return ReadText(input);
                case 5: return Floats(input, 2);
                case 6: case 9: case 10: case 14: return Floats(input, 4);
                case 7: return Floats(input, 3);
                case 8: case 11: return Floats(input, 6);
                case 12: return Floats(input, 9);
                case 13: return Floats(input, 12);
                case 15: return ReadPath(input);
                case 16: return null; // A RID has no transferable payload.
                case 17:
                    if (!wide) throw new InvalidDataException("Unexpected serialized Godot object.");
                    long id = checked((long)input.ReadUInt64());
                    return id == 0 ? null : (object)id;
                case 18:
                    int entries = Count(input, input.ReadUInt32() & 0x7fffffffu, 8);
                    var map = new Dictionary<object, object>();
                    for (int i = 0; i < entries; i++)
                    {
                        object key = Variant(input, depth + 1);
                        map[key ?? DBNull.Value] = Variant(input, depth + 1);
                    }
                    return map;
                case 19:
                    int count = Count(input, input.ReadUInt32() & 0x7fffffffu, 4);
                    var values = new object[count];
                    for (int i = 0; i < count; i++) values[i] = Variant(input, depth + 1);
                    return values;
                case 20:
                    int bytes = Count(input, input.ReadUInt32(), 1);
                    byte[] data = input.ReadBytes(bytes);
                    if (input.ReadBytes((-bytes) & 3).Length != ((-bytes) & 3)) throw new EndOfStreamException();
                    return data;
                case 21:
                    int ints = Count(input, input.ReadUInt32(), 4);
                    var numbers = new int[ints];
                    for (int i = 0; i < ints; ++i) numbers[i] = input.ReadInt32();
                    return numbers;
                case 22: case 24: case 25: case 26:
                    int width = (kind & 255) == 22 ? 1 : checked((int)(kind & 255) - 22);
                    int items = Count(input, input.ReadUInt32(), width * 4);
                    return Floats(input, items * width);
                case 23:
                    int strings = Count(input, input.ReadUInt32(), 4);
                    var texts = new string[strings];
                    // PoolStringArray elements include a C string terminator on the wire.
                    for (int i = 0; i < strings; ++i) texts[i] = ReadText(input).TrimEnd('\0');
                    return texts;
                default: throw new InvalidDataException("Unsupported Godot Variant in the HUSTLE reply.");
            }
        }

        private static void WriteCommand(BinaryWriter output, params object[] arguments)
        {
            using (var buffer = new MemoryStream())
            using (var data = new BinaryWriter(buffer))
            {
                data.Write(19); // Variant::ARRAY
                data.Write(arguments.Length);
                foreach (object arg in arguments)
                {
                    if (arg is string)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes((string)arg);
                        data.Write(4);
                        data.Write(bytes.Length);
                        data.Write(bytes);
                        for (int i = 0; i < ((-bytes.Length) & 3); ++i) data.Write((byte)0);
                    }
                    else if (arg is bool)
                    {
                        data.Write(1);
                        data.Write((bool)arg ? 1 : 0);
                    }
                    else if (arg is int)
                    {
                        data.Write(2);
                        data.Write((int)arg);
                    }
                    else if (arg is long)
                    {
                        data.Write(2 | 0x10000);
                        data.Write((long)arg);
                    }
                    else if (arg is double || arg is float)
                    {
                        data.Write(3 | 0x10000);
                        data.Write(Convert.ToDouble(arg));
                    }
                    else
                    {
                        throw new ArgumentException("Unsupported practice value.");
                    }
                }
                output.Write(checked((int)buffer.Length));
                output.Write(buffer.ToArray());
            }
        }

        private void Fail(IOException reason)
        {
            lock (state)
            {
                if (disconnected != null) return;
                disconnected = reason;
                pending = null;
                Monitor.PulseAll(state);
            }
            client.Close();
        }

        public void Dispose()
        {
            Fail(new IOException("The practice trainer disconnected from HUSTLE."));
        }
    }
}
