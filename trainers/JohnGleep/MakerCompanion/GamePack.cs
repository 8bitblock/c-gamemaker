using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace JohnGleep.Maker
{
    // The copied engine starts a loose project, then trainer_tree mounts the current
    // installed PCK before Godot creates its ordinary autoloads and main scene.
    internal static class GamePack
    {
        private const int MaximumDirectoryBytes = 16 * 1024 * 1024;
        private const int MaximumMetadataBytes = 4 * 1024 * 1024;
        private const int MaximumEarlyResourceBytes = 32 * 1024 * 1024;
        private const string MainLoopKey = "application/run/main_loop_type";
        private const string MainLoopClass = "JohnGleepTrainerTree";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly object PrepareGate = new object();

        internal static string Prepare(string originalExe, string cacheDir, string bootstrapScript)
        {
            if (string.IsNullOrWhiteSpace(originalExe) || string.IsNullOrWhiteSpace(cacheDir))
                throw new ArgumentException("Select the installed JOHN GLEEP executable and a trainer cache directory.");
            if (string.IsNullOrWhiteSpace(bootstrapScript) || Utf8.GetByteCount(bootstrapScript) > MaximumMetadataBytes)
                throw new ArgumentException("The trainer bootstrap script is missing or too large.", "bootstrapScript");
            string original = Path.GetFullPath(originalExe);
            string installedDir = Path.GetDirectoryName(original);
            string cache = Path.GetFullPath(cacheDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (cache.Length == 0 || IsWithin(cache, installedDir) || IsWithin(installedDir, cache))
                throw new IOException("The trainer cache must be separate from the installed game directory.");
            if (!File.Exists(original)) throw new FileNotFoundException("The installed JOHN GLEEP executable was not found.", original);
            string packPath = Path.ChangeExtension(original, ".pck");
            if (!File.Exists(packPath)) throw new FileNotFoundException("The installed JOHN GLEEP resource pack was not found.", packPath);

            lock (PrepareGate)
            {
                var metadata = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var nativeCopies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var pack = new PackReader(packPath))
                {
                    metadata.Add("project.binary", PatchProject(pack.Read("project.binary", MaximumMetadataBytes)));
                    metadata.Add(".godot/global_script_class_cache.cfg", PatchClasses(pack.Read(".godot/global_script_class_cache.cfg", MaximumMetadataBytes)));
                    metadata.Add(".godot/uid_cache.bin", pack.Read(".godot/uid_cache.bin", MaximumMetadataBytes));
                    AddEarlyResources(pack, metadata);
                    byte[] extensionList = pack.Read(".godot/extension_list.cfg", 64 * 1024);
                    metadata.Add(".godot/extension_list.cfg", extensionList);
                    string[] extensions = Utf8.GetString(extensionList).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (extensions.Length > 32) throw new InvalidDataException("Too many game extensions in the resource pack.");
                    foreach (string raw in extensions)
                    {
                        string extension = ResourcePath(raw.Trim());
                        if (!extension.EndsWith(".gdextension", StringComparison.Ordinal))
                            throw new InvalidDataException("Unsupported extension entry: " + extension);
                        byte[] config = pack.Read(extension, 256 * 1024);
                        metadata.Add(extension, config);
                        foreach (string resource in WindowsLibraries(Utf8.GetString(config)))
                        {
                            string relative = ResourcePath(resource);
                            string source = Destination(installedDir, relative);
                            if (!File.Exists(source)) source = Path.Combine(installedDir, Path.GetFileName(relative));
                            if (!File.Exists(source))
                                throw new FileNotFoundException("A native game extension is missing. Verify the game files before starting its trainer.", source);
                            if (new FileInfo(source).Length > 128L * 1024 * 1024)
                                throw new InvalidDataException("The native game extension exceeds the bootstrap size limit.");
                            nativeCopies[relative] = source;
                            // Exported Godot games also resolve extension dependencies beside the EXE.
                            string basename = Path.GetFileName(relative);
                            string previous;
                            if (nativeCopies.TryGetValue(basename, out previous) && !string.Equals(previous, source, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Conflicting native extension filenames: " + basename);
                            nativeCopies[basename] = source;
                        }
                    }
                }
                metadata.Add("trainer_tree.gd", Utf8.GetBytes(bootstrapScript));
                Directory.CreateDirectory(cache);
                RejectReparseParents(cache, cache);
                using (new FileStream(Path.Combine(cache, ".prepare.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    string cachedExe = Destination(cache, Path.GetFileName(original));
                    // A same-name PCK would bypass the deliberately loose bootstrap project.
                    if (File.Exists(Path.ChangeExtension(cachedExe, ".pck")) || File.Exists(cachedExe + ".pck") || File.Exists(Path.Combine(cache, "project.godot")))
                        throw new IOException("The trainer cache contains a conflicting game project. Use a fresh cache directory.");
                    foreach (var item in metadata) WriteIfChanged(cache, item.Key, item.Value);
                    foreach (var item in nativeCopies) CopyIfChanged(item.Value, cache, item.Key);
                    CopyIfChanged(original, cache, Path.GetFileName(original));
                    return cachedExe;
                }
            }
        }

        private static byte[] PatchProject(byte[] original)
        {
            using (var input = new MemoryStream(original, false))
            using (var reader = new BinaryReader(input, Utf8))
            using (var output = new MemoryStream())
            using (var writer = new BinaryWriter(output, Utf8))
            {
                if (reader.ReadUInt32() != 0x47464345) throw new InvalidDataException("The Godot project settings header is invalid.");
                uint count = reader.ReadUInt32();
                if (count > 10000) throw new InvalidDataException("Too many Godot project settings.");
                writer.Write(0x47464345u);
                writer.Write(count);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                bool replaced = false;
                for (uint i = 0; i < count; i++)
                {
                    int recordStart = checked((int)input.Position);
                    int keySize = BoundedLength(reader, 4096);
                    string key = Utf8.GetString(ReadExact(reader, keySize));
                    if (!keys.Add(key)) throw new InvalidDataException("Duplicate Godot project setting: " + key);
                    int valueSize = BoundedLength(reader, MaximumMetadataBytes);
                    ReadExact(reader, valueSize);
                    if (key == MainLoopKey)
                    {
                        WriteMainLoop(writer);
                        replaced = true;
                    }
                    else writer.Write(original, recordStart, checked((int)input.Position - recordStart));
                }
                if (input.Position != input.Length) throw new InvalidDataException("Trailing data in Godot project settings.");
                if (!replaced)
                {
                    WriteMainLoop(writer);
                    output.Position = 4;
                    writer.Write(checked(count + 1));
                }
                return output.ToArray();
            }
        }

        private static void WriteMainLoop(BinaryWriter writer)
        {
            byte[] key = Utf8.GetBytes(MainLoopKey), value = Utf8.GetBytes(MainLoopClass);
            int padding = (4 - value.Length % 4) % 4;
            writer.Write(key.Length);
            writer.Write(key);
            writer.Write(8 + value.Length + padding);
            writer.Write(4u); // Variant::STRING
            writer.Write(value.Length);
            writer.Write(value);
            writer.Write(new byte[padding]);
        }

        private static byte[] PatchClasses(byte[] original)
        {
            string text = Utf8.GetString(original);
            if (text.IndexOf(MainLoopClass, StringComparison.Ordinal) >= 0)
                throw new InvalidDataException("The game already declares the trainer bootstrap class.");
            int end = text.LastIndexOf(']');
            if (end < 0 || !Regex.IsMatch(text, @"^\s*list\s*=", RegexOptions.CultureInvariant))
                throw new InvalidDataException("The Godot global script class cache is unsupported.");
            string tail = text.Substring(end + 1).Trim();
            if (tail != "" && tail != ")") throw new InvalidDataException("Unexpected data after the script class cache.");
            string prefix = text.Substring(0, end).TrimEnd();
            if (!prefix.EndsWith("}", StringComparison.Ordinal) && !prefix.EndsWith("[", StringComparison.Ordinal))
                throw new InvalidDataException("The Godot script class list is incomplete.");
            string separator = prefix.EndsWith("}", StringComparison.Ordinal) ? ", " : "";
            string entry = "{\n\"base\": &\"SceneTree\",\n\"class\": &\"" + MainLoopClass + "\",\n" +
                "\"icon\": \"\",\n\"is_abstract\": false,\n\"is_tool\": false,\n" +
                "\"language\": &\"GDScript\",\n\"path\": \"res://trainer_tree.gd\"\n}";
            return Utf8.GetBytes(prefix + separator + entry + text.Substring(end));
        }

        private static IEnumerable<string> WindowsLibraries(string config)
        {
            string section = "";
            bool foundLibrary = false;
            foreach (string raw in config.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal)) { section = line; continue; }
                int equal = line.IndexOf('=');
                if (equal <= 0) continue;
                string key = line.Substring(0, equal).Trim();
                string[] tags = key.Split('.');
                if (!tags.Contains("windows") || !tags.Contains("x86_64")) continue;
                bool library = section == "[libraries]" && tags.Contains("release") && !tags.Contains("debug");
                bool dependency = section == "[dependencies]" && !tags.Contains("debug");
                if (!library && !dependency) continue;
                MatchCollection matches = Regex.Matches(line.Substring(equal + 1), "\"(res://[^\"\\\\]+)\"", RegexOptions.CultureInvariant);
                if (matches.Count == 0) throw new InvalidDataException("Unsupported Windows extension path in the game pack.");
                foreach (Match match in matches)
                {
                    string resource = match.Groups[1].Value;
                    if (!resource.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unsupported Windows extension dependency: " + resource);
                    yield return resource;
                }
                foundLibrary |= library;
            }
            if (!foundLibrary) throw new InvalidDataException("The game extension has no supported Windows x64 release library.");
        }

        // TranslationServer, AudioServer, the window/cursor and ThemeDB load their
        // project resources before the custom SceneTree gets a chance to mount the
        // installed pack. Copy only these settings' bounded dependency closure.
        private static void AddEarlyResources(PackReader pack, Dictionary<string, byte[]> output)
        {
            Dictionary<ulong, string> uids = ReadUidCache(output[".godot/uid_cache.bin"]);
            var queue = new Queue<string>(EarlyResourceSettings(output["project.binary"]));
            var visited = new HashSet<string>(StringComparer.Ordinal);
            long total = output.Values.Sum(value => (long)value.Length);
            while (queue.Count != 0)
            {
                string reference = queue.Dequeue();
                string uidPath;
                if (reference.StartsWith("uid://", StringComparison.Ordinal))
                {
                    if (!uids.TryGetValue(ParseUid(reference), out uidPath))
                        throw new InvalidDataException("An early game resource UID is missing: " + reference);
                    reference = uidPath;
                }
                string logical = ResourcePath(reference);
                if (!visited.Add(logical)) continue;
                if (visited.Count > 4096) throw new InvalidDataException("Too many early game resource dependencies.");
                bool found = false;
                foreach (string path in new[] { logical, logical + ".import", logical + ".remap" })
                {
                    if (!pack.Contains(path)) continue;
                    found = true;
                    byte[] data;
                    if (!output.TryGetValue(path, out data))
                    {
                        data = pack.Read(path, MaximumEarlyResourceBytes);
                        total += data.Length;
                        if (total > MaximumEarlyResourceBytes)
                            throw new InvalidDataException("The game's early resource dependencies exceed the 32 MB bootstrap limit.");
                        output.Add(path, data);
                    }
                    if (path.EndsWith(".import", StringComparison.Ordinal) || path.EndsWith(".remap", StringComparison.Ordinal))
                    {
                        string section = "";
                        foreach (string raw in Utf8.GetString(data).TrimEnd('\0').Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string line = raw.Trim();
                            if (line.StartsWith("[", StringComparison.Ordinal)) { section = line; continue; }
                            if (section != "[remap]") continue;
                            Match target = Regex.Match(line, "^path(?:\\.[A-Za-z0-9_]+)?\\s*=\\s*\"(res://[^\"\\\\]+)\"", RegexOptions.CultureInvariant);
                            if (target.Success) queue.Enqueue(target.Groups[1].Value);
                        }
                    }
                    else if (data.Length >= 4 && data[0] == 'R' && data[1] == 'S' && (data[2] == 'R' || data[2] == 'C') && data[3] == 'C')
                    {
                        foreach (string dependency in BinaryDependencies(data, uids, path)) queue.Enqueue(dependency);
                    }
                    else if (path.EndsWith(".tres", StringComparison.Ordinal) || path.EndsWith(".tscn", StringComparison.Ordinal))
                    {
                        foreach (Match dependency in Regex.Matches(Utf8.GetString(data), "\\[ext_resource[^\\]]*\\bpath=\"(res://[^\"\\\\]+)\"", RegexOptions.CultureInvariant))
                            queue.Enqueue(dependency.Groups[1].Value);
                    }
                }
                if (!found) throw new InvalidDataException("The game pack is missing an early startup resource: " + logical);
            }
        }

        private static Dictionary<ulong, string> ReadUidCache(byte[] bytes)
        {
            var result = new Dictionary<ulong, string>();
            using (var reader = new BinaryReader(new MemoryStream(bytes, false), Utf8))
            {
                uint count = reader.ReadUInt32();
                if (count > 100000) throw new InvalidDataException("The game UID cache exceeds the entry limit.");
                for (uint i = 0; i < count; i++)
                {
                    ulong uid = reader.ReadUInt64();
                    string path = Utf8.GetString(ReadExact(reader, BoundedLength(reader, 4096)));
                    if (result.ContainsKey(uid)) throw new InvalidDataException("A duplicate resource UID was found.");
                    result.Add(uid, path);
                }
                if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Trailing data in the game UID cache.");
            }
            return result;
        }

        private static ulong ParseUid(string uid)
        {
            if (!uid.StartsWith("uid://", StringComparison.Ordinal) || uid.Length < 7 || uid.Length > 19)
                throw new InvalidDataException("An invalid Godot resource UID was found.");
            ulong value = 0;
            for (int i = 6; i < uid.Length; i++)
            {
                char c = uid[i];
                int digit = c >= 'a' && c <= 'y' ? c - 'a' : c >= '0' && c <= '8' ? c - '0' + 25 : -1;
                if (digit < 0) throw new InvalidDataException("An invalid Godot resource UID was found.");
                value = checked(value * 34 + (uint)digit);
            }
            return value & 0x7fffffffffffffffUL;
        }

        private static IEnumerable<string> EarlyResourceSettings(byte[] project)
        {
            using (var reader = new BinaryReader(new MemoryStream(project, false), Utf8))
            {
                reader.ReadUInt32();
                uint count = reader.ReadUInt32();
                for (uint i = 0; i < count; i++)
                {
                    string key = Utf8.GetString(ReadExact(reader, BoundedLength(reader, 4096)));
                    byte[] value = ReadExact(reader, BoundedLength(reader, MaximumMetadataBytes));
                    bool translations = key == "internationalization/locale/translations";
                    bool single = key == "audio/buses/default_bus_layout" || key == "application/config/icon" ||
                        key == "application/boot_splash/image" || key == "display/mouse_cursor/custom_image" ||
                        key == "gui/theme/custom" || key == "gui/theme/custom_font";
                    if (!translations && !single) continue;
                    using (var variant = new BinaryReader(new MemoryStream(value, false), Utf8))
                    {
                        uint type = variant.ReadUInt32();
                        uint length = translations ? variant.ReadUInt32() : 1;
                        if (type != (translations ? 34u : 4u) || length > 4096)
                            throw new InvalidDataException("An early game resource setting has an unsupported type: " + key);
                        for (uint item = 0; item < length; item++)
                        {
                            int byteCount = BoundedLength(variant, 4096);
                            string path = Utf8.GetString(ReadExact(variant, byteCount)).TrimEnd('\0');
                            ReadExact(variant, (4 - byteCount % 4) % 4);
                            if (!string.IsNullOrEmpty(path)) yield return path;
                        }
                        if (variant.BaseStream.Position != variant.BaseStream.Length)
                            throw new InvalidDataException("Trailing data in early resource setting: " + key);
                    }
                }
            }
        }

        private static IEnumerable<string> BinaryDependencies(byte[] data, Dictionary<ulong, string> uids, string resourcePath)
        {
            if (data[2] == 'C')
            {
                foreach (string dependency in VerifiedCompressedDependencies(data, resourcePath)) yield return dependency;
                yield break;
            }
            using (var reader = new BinaryReader(new MemoryStream(data, false), Utf8))
            {
                if (reader.ReadUInt32() != 0x43525352)
                    throw new InvalidDataException("A compressed early game resource requires a newer trainer bootstrap: " + resourcePath);
                if (reader.ReadUInt32() != 0) throw new InvalidDataException("Big-endian early resources are unsupported.");
                reader.ReadUInt32(); // real64
                if (reader.ReadUInt32() != 4) throw new InvalidDataException("Unsupported early resource engine version.");
                reader.ReadUInt32(); // minor
                uint version = reader.ReadUInt32();
                if (version < 4 || version > 6) throw new InvalidDataException("Unsupported early resource format version.");
                ReadResourceString(reader); // resource type
                reader.ReadUInt64(); // import metadata offset
                uint flags = reader.ReadUInt32();
                if ((flags & ~15u) != 0) throw new InvalidDataException("Unsupported early resource header flags.");
                reader.ReadUInt64(); // resource's own UID
                if ((flags & 8) != 0) ReadResourceString(reader);
                ReadExact(reader, 11 * 4); // reserved fields
                uint strings = reader.ReadUInt32();
                if (strings > 100000) throw new InvalidDataException("An early resource string table is too large.");
                for (uint i = 0; i < strings; i++) ReadResourceString(reader);
                uint count = reader.ReadUInt32();
                if (count > 4096) throw new InvalidDataException("Too many external resources in an early dependency.");
                for (uint i = 0; i < count; i++)
                {
                    ReadResourceString(reader); // dependency type
                    string path = ReadResourceString(reader);
                    if ((flags & 2) != 0)
                    {
                        ulong uid = reader.ReadUInt64();
                        string resolved;
                        if (uid != ulong.MaxValue && uids.TryGetValue(uid, out resolved)) path = resolved;
                    }
                    if (!path.StartsWith("res://", StringComparison.Ordinal) && !path.StartsWith("uid://", StringComparison.Ordinal))
                        throw new InvalidDataException("An early resource uses an unsupported relative dependency.");
                    yield return path;
                }
            }
        }

        private static string[] VerifiedCompressedDependencies(byte[] data, string resourcePath)
        {
            // These six RSCC FontFile dependency tables were decoded offline from
            // JOHN GLEEP 1.0.4 with the Godot 4.6 resource/block formats. Comfortaa
            // has three real fallback dependencies; the four fallback fonts have
            // none. SHA-256 binds this information to the complete original bytes.
            // A changed compressed import is deliberately rejected for review;
            // it must never silently lose its fallback fonts or other resources.
            if (!resourcePath.EndsWith(".fontdata", StringComparison.Ordinal))
                throw new InvalidDataException("An unknown compressed startup resource needs a trainer compatibility review: " + resourcePath);
            string digest;
            using (var sha = SHA256.Create()) digest = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
            switch (digest)
            {
                case "aabe5cde34442bc3c0496bddaf9639fbc09570fbf9f4ae96409a7a5e7833b56d":
                    return new[] {
                        "res://resources/fonts/fallbacks/cyrillic/Huninn-Regular.ttf",
                        "res://resources/fonts/fallbacks/cjk/KosugiMaru-Regular.ttf",
                        "res://resources/fonts/fallbacks/cjk/NotoSansSC-Regular.ttf"
                    };
                case "9c194d7f4d338e08f0f63f65f34e284d998bf26d4bc21ccb2d4fd98d5d14c32f":
                    return new[] {
                        "res://resources/fonts/fallbacks/cyrillic/Huninn-Regular.ttf",
                        "res://resources/fonts/fallbacks/cjk/KosugiMaru-Regular.ttf",
                        "res://resources/fonts/fallbacks/cjk/NotoSansSC-Bold.ttf"
                    };
                case "7e2c30eb642d832e47a99c4c10a38eb844925bab0a488dcaa58d51258e9c09ca":
                case "07dd6c6dee880a353e59a15bacfa8ef91b313ad4cf1cee388fc16a6a89784521":
                case "0f03fdcdc7d6e6d5174cdbd56ff84202a16b1a5423b3d38cbcdaf60ebb24a5c6":
                case "1579115dd85b6da3cb30591b1017b5c5c76203743e90349d103ffde33d7bb98b":
                    return new string[0];
                default:
                    throw new InvalidDataException("A compressed startup font changed. Refresh this trainer after a compatibility review: " + resourcePath);
            }
        }

        private static string ReadResourceString(BinaryReader reader)
        {
            return Utf8.GetString(ReadExact(reader, BoundedLength(reader, MaximumMetadataBytes))).TrimEnd('\0');
        }

        private static bool IsWithin(string candidate, string parent)
        {
            string basePath = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(candidate, basePath, StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string ResourcePath(string raw)
        {
            string path = raw.StartsWith("res://", StringComparison.Ordinal) ? raw.Substring(6) : raw;
            if (path.Length == 0 || path.Length > 4096 || path.IndexOfAny(new[] { '\\', ':', '\0' }) >= 0)
                throw new InvalidDataException("Invalid game resource path.");
            foreach (string part in path.Split('/'))
            {
                if (part == "" || part == "." || part == ".." || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("Invalid game resource path: " + path);
            }
            return path;
        }

        private static string Destination(string directory, string relative)
        {
            string result = Path.GetFullPath(Path.Combine(directory, ResourcePath(relative).Replace('/', Path.DirectorySeparatorChar)));
            if (!IsWithin(result, directory)) throw new InvalidDataException("A resource path escapes the trainer cache.");
            return result;
        }

        private static void RejectReparseParents(string cache, string target)
        {
            string candidate = target;
            while (!string.IsNullOrEmpty(candidate))
            {
                if ((Directory.Exists(candidate) || File.Exists(candidate)) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The trainer cache must not contain redirected folders or files.");
                if (string.Equals(candidate, cache, StringComparison.OrdinalIgnoreCase)) break;
                candidate = Path.GetDirectoryName(candidate);
            }
        }

        private static void WriteIfChanged(string cache, string relative, byte[] data)
        {
            string destination = Destination(cache, relative);
            RejectReparseParents(cache, destination);
            if (File.Exists(destination) && new FileInfo(destination).Length == data.Length && File.ReadAllBytes(destination).SequenceEqual(data)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllBytes(destination, data);
        }

        private static void CopyIfChanged(string source, string cache, string relative)
        {
            string destination = Destination(cache, relative);
            RejectReparseParents(cache, destination);
            if (File.Exists(destination) && new FileInfo(source).Length == new FileInfo(destination).Length)
            {
                using (var hash = SHA256.Create())
                using (var input = File.OpenRead(source))
                using (var existing = File.OpenRead(destination))
                    if (hash.ComputeHash(input).SequenceEqual(hash.ComputeHash(existing))) return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.Copy(source, destination, true);
        }

        private static int BoundedLength(BinaryReader reader, int maximum)
        {
            uint length = reader.ReadUInt32();
            if (length > maximum || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("A game metadata record exceeds its bounds.");
            return (int)length;
        }

        private static byte[] ReadExact(BinaryReader reader, int length)
        {
            byte[] result = reader.ReadBytes(length);
            if (result.Length != length) throw new EndOfStreamException("The game resource pack was truncated.");
            return result;
        }

        private sealed class PackEntry
        {
            internal long Offset, Size;
            internal byte[] Digest;
            internal uint Flags;
        }

        private sealed class PackReader : IDisposable
        {
            private readonly FileStream file;
            private readonly BinaryReader reader;
            private readonly Dictionary<string, PackEntry> entries = new Dictionary<string, PackEntry>(StringComparer.Ordinal);

            internal PackReader(string path)
            {
                file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                reader = new BinaryReader(file, Utf8);
                try
                {
                    if (file.Length < 44 || reader.ReadUInt32() != 0x43504447 || reader.ReadUInt32() != 3 || reader.ReadUInt32() != 4)
                        throw new InvalidDataException("This trainer requires an unencrypted Godot 4 format-3 resource pack.");
                    reader.ReadUInt32(); // Engine minor and patch are allowed to change.
                    reader.ReadUInt32();
                    uint flags = reader.ReadUInt32();
                    if ((flags & ~2u) != 0) throw new InvalidDataException("Encrypted or sparse game resource packs are unsupported.");
                    ulong fileBase = reader.ReadUInt64(), directory = reader.ReadUInt64();
                    if (fileBase > (ulong)file.Length || directory < 40 || directory > (ulong)file.Length - 4)
                        throw new InvalidDataException("The game resource pack directory is outside the file.");
                    file.Position = (long)directory;
                    uint count = reader.ReadUInt32();
                    if (count > 100000) throw new InvalidDataException("The game resource pack has too many entries.");
                    for (uint i = 0; i < count; i++)
                    {
                        if (file.Position - (long)directory > MaximumDirectoryBytes - 40)
                            throw new InvalidDataException("The game resource directory exceeds the size limit.");
                        int length = BoundedLength(reader, 4096);
                        if (length == 0) throw new InvalidDataException("An empty game resource path was found.");
                        string name = ResourcePath(Utf8.GetString(ReadExact(reader, length)).TrimEnd('\0'));
                        ulong offset = reader.ReadUInt64(), size = reader.ReadUInt64();
                        byte[] digest = ReadExact(reader, 16);
                        uint entryFlags = reader.ReadUInt32();
                        if (offset > (ulong)file.Length - fileBase || size > (ulong)file.Length - fileBase - offset)
                            throw new InvalidDataException("A game resource extends outside the pack.");
                        if (entries.ContainsKey(name)) throw new InvalidDataException("Duplicate resource in the game pack: " + name);
                        entries.Add(name, new PackEntry { Offset = (long)(fileBase + offset), Size = (long)size, Digest = digest, Flags = entryFlags });
                    }
                    if (file.Position - (long)directory > MaximumDirectoryBytes)
                        throw new InvalidDataException("The game resource directory exceeds the size limit.");
                }
                catch { reader.Dispose(); throw; }
            }

            internal byte[] Read(string path, int maximum)
            {
                PackEntry entry;
                if (!entries.TryGetValue(path, out entry)) throw new InvalidDataException("The game pack is missing bootstrap metadata: " + path);
                if (entry.Flags != 0 || entry.Size > maximum) throw new InvalidDataException("Unsupported or oversized game metadata: " + path);
                file.Position = entry.Offset;
                byte[] result = ReadExact(reader, (int)entry.Size);
                using (var md5 = MD5.Create())
                    if (!md5.ComputeHash(result).SequenceEqual(entry.Digest)) throw new InvalidDataException("Game resource checksum failed: " + path);
                return result;
            }

            internal bool Contains(string path) { return entries.ContainsKey(path); }

            public void Dispose() { reader.Dispose(); }
        }
    }
}
