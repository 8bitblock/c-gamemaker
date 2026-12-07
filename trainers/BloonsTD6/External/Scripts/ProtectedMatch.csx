// Embedded in each control. Exact GameAssembly SHA-256:
// CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C.
// External data access only: no adapter, injected code, or target method calls.
public sealed class ProtectedBtdMatch
{
    private readonly TrainerStudio.Core.ITrainerScriptApi api;
    private readonly System.Collections.Generic.List<TrainerStudio.Core.MemoryCompareRange> guards = new();
    private ulong konFuzeClass, seededRandomClass;
    public ProtectedBtdMatch(TrainerStudio.Core.ITrainerScriptApi api) { this.api = api; }
    private static void Require(bool condition, string message) { if (!condition) throw new System.InvalidOperationException(message); }
    private static bool Overlaps(ulong first, int firstLength, ulong second, int secondLength)
    { return first < second + (ulong)secondLength && second < first + (ulong)firstLength; }
    private byte[] Bytes(ulong address, int length)
    {
        Require(address >= 65536 && address < 0x0000800000000000UL - (ulong)length && length > 0 && length <= 2048, "Invalid or oversized object address.");
        return api.ReadBytes(address, length);
    }
    private byte[] Capture(ulong address, int length)
    {
        byte[] bytes = Bytes(address, length);
        guards.Add(new TrainerStudio.Core.MemoryCompareRange(address, bytes));
        return bytes;
    }
    private static ulong Pointer(byte[] bytes, int offset = 0)
    {
        ulong pointer = System.BitConverter.ToUInt64(bytes, offset);
        Require(pointer >= 65536 && pointer < 0x0000800000000000UL && (pointer & 7) == 0, "A required match object is absent or has an invalid pointer.");
        return pointer;
    }
    private ulong Link(ulong address) { return Pointer(Capture(address, 8)); }
    private static ulong StringPointer(byte[] bytes, int offset)
    {
        // IL2CPP metadata strings are packed UTF-8 bytes, not aligned objects.
        ulong pointer = System.BitConverter.ToUInt64(bytes, offset);
        Require(pointer >= 65536 && pointer < 0x0000800000000000UL - 192, "An IL2CPP type-name string is absent or outside readable address bounds.");
        return pointer;
    }
    private string CString(ulong address)
    {
        var bytes = new System.Collections.Generic.List<byte>();
        for (int offset = 0; offset < 192; offset += 8)
        {
            byte[] part = Bytes(address + (ulong)offset, 8);
            foreach (byte value in part)
            {
                if (value == 0) return System.Text.Encoding.ASCII.GetString(bytes.ToArray());
                Require(value >= 32 && value <= 126, "An IL2CPP type name is invalid.");
                bytes.Add(value);
            }
        }
        throw new System.InvalidOperationException("An IL2CPP type name exceeds the bound.");
    }
    private void Type(ulong klass, string expected)
    {
        byte[] names = Bytes(klass + 16, 16);
        string name = CString(StringPointer(names, 0)), space = CString(StringPointer(names, 8));
        Require((space.Length == 0 ? name : space + "." + name) == expected, "Unexpected object type; expected " + expected + ".");
    }
    private void Object(ulong address, string expected) { Type(Link(address), expected); }
    private ulong ClassRoot(uint rva, string expected)
    {
        ulong slot = api.Resolve(new TrainerStudio.Core.AddressRecipe { Kind = TrainerStudio.Core.AddressKind.ModuleOffset, Module = "GameAssembly.dll", Offset = rva });
        ulong klass = Link(slot); Type(klass, expected); return klass;
    }
    private sealed class Value
    {
        public ulong Address, Buffer;
        public byte[] ObjectBytes = System.Array.Empty<byte>(), BufferBytes = System.Array.Empty<byte>();
        public double Current;
        public int Index, Offset;
    }
    private static long Next(long seed)
    {
        Require(seed > 0 && seed < 2147483647, "Invalid protected-value seed.");
        return seed * 16807 % 2147483647;
    }
    private static int EncryptionOffset(long seed) { return (int)(seed % 999999) + 99999; }
    private Value ReadValue(ulong address)
    {
        byte[] value = Capture(address, 64); ulong klass = Pointer(value);
        Require(klass == konFuzeClass, "The protected value has a different runtime class.");
        ulong statics = Link(klass + 184);
        Require(Capture(statics + 8, 1)[0] == 0, "The game's protected-value state is already flagged; no changes applied.");
        ulong rng = Pointer(value, 16), encryptionRng = Pointer(value, 24), buffer = Pointer(value, 56);
        Require(!Overlaps(rng, 24, encryptionRng, 24) && !Overlaps(buffer, 112, address, 64) &&
            !Overlaps(rng, 24, address, 64) && !Overlaps(encryptionRng, 24, address, 64) &&
            !Overlaps(rng, 24, buffer, 112) && !Overlaps(encryptionRng, 24, buffer, 112), "Protected object references overlap.");
        byte[] random = Capture(rng, 24), encryption = Capture(encryptionRng, 24), slots = Capture(buffer, 112);
        Require(Pointer(random) == seededRandomClass && Pointer(encryption) == seededRandomClass, "A protected-value RNG has a different runtime class.");
        Type(Pointer(slots), "System.Double[]");
        Require(System.BitConverter.ToUInt64(slots, 16) == 0 && System.BitConverter.ToUInt64(slots, 24) == 10, "Expected a one-dimensional ten-element value buffer.");
        long indexSeed = System.BitConverter.ToInt64(random, 16); _ = Next(indexSeed);
        int index = (int)(indexSeed % 10);
        long first = Next(System.BitConverter.ToInt64(value, 32)), seed = first;
        int offset = EncryptionOffset(first);
        double honey = System.BitConverter.ToDouble(value, 40), pot = System.BitConverter.ToDouble(value, 48);
        double encoded = System.BitConverter.ToDouble(slots, 32 + index * 8);
        Require(double.IsFinite(honey) && double.IsFinite(pot) && double.IsFinite(encoded) && encoded - offset == honey, "The protected value snapshot is inconsistent; no changes applied. Activate again after the game finishes updating.");
        for (int i = 0; i < 10; i++)
        {
            if (i == index) continue;
            seed = Next(seed);
            Require(System.BitConverter.ToDouble(slots, 32 + i * 8) == EncryptionOffset(seed), "The protected value's decoy sequence is inconsistent; no changes applied.");
        }
        long current = System.BitConverter.ToInt64(encryption, 16);
        Require(current == first || current == seed, "The protected value is mid-update; no changes applied.");
        return new Value { Address = address, Buffer = buffer, ObjectBytes = value, BufferBytes = slots, Current = honey, Index = index, Offset = offset };
    }
    private void Patch(ulong address, byte[] before, byte[] after) { guards.Add(new TrainerStudio.Core.MemoryCompareRange(address, before, after)); }
    private static byte[] Slice(byte[] source, int offset, int length)
    {
        byte[] copy = new byte[length]; System.Array.Copy(source, offset, copy, 0, length); return copy;
    }
    private void Plan(Value value, double target)
    {
        Require(double.IsFinite(target) && target >= 0 && target <= 1000000, "The requested value is outside the supported bounds.");
        double encoded = target + value.Offset;
        Require(double.IsFinite(encoded) && encoded - value.Offset == target, "This amount cannot be encoded exactly; no changes applied.");
        Patch(value.Buffer + 32 + (ulong)value.Index * 8, Slice(value.BufferBytes, 32 + value.Index * 8, 8), System.BitConverter.GetBytes(encoded));
        Patch(value.Address + 40, Slice(value.ObjectBytes, 40, 8), System.BitConverter.GetBytes(target));
        Patch(value.Address + 48, Slice(value.ObjectBytes, 48, 8), System.BitConverter.GetBytes(value.Current));
    }
    private void Report(string key, string label, double value) { api.ReportState(key, label, value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); }
    public void Run(string operation, int input, int secondaryInput = 0)
    {
        Require(operation == "inspect" || operation == "add-cash" || operation == "set-cash" || operation == "set-lives" ||
            operation == "top-up-cash" || operation == "spend-cash" || operation == "scale-cash" || operation == "cap-cash" ||
            operation == "heal-lives" || operation == "lose-lives" || operation == "restore-lives" || operation == "percent-lives" ||
            operation == "rescue" || operation == "glass-cannon" || operation == "buy-lives" || operation == "sell-lives", "Unknown match action.");
        guards.Clear();
        ulong inGameClass = ClassRoot(0x4F24670, "Assets.Scripts.Unity.UI_New.InGame.InGame");
        ulong bridgeClass = ClassRoot(0x4F761A8, "Assets.Scripts.Unity.Bridge.UnityToSimulation");
        ulong simulationClass = ClassRoot(0x4F1CFC0, "Assets.Scripts.Simulation.Simulation");
        konFuzeClass = ClassRoot(0x4F3C4C0, "Assets.Scripts.Utils.KonFuze");
        seededRandomClass = ClassRoot(0x4FDF530, "NinjaKiwi.Common.SeededRandom");
        ulong inGame = Link(Link(inGameClass + 184));
        Require(Link(inGame) == inGameClass, "The active InGame instance changed type.");
        Require(System.BitConverter.ToUInt64(Capture(inGame + 224, 8)) == 0, "These controls support a single-player match only.");
        ulong contexts = Link(inGame + 112); Object(contexts, "System.Collections.Generic.List`1");
        Require(System.BitConverter.ToInt32(Capture(contexts + 24, 4)) == 1, "Exactly one local player context is required.");
        ulong bridge = Link(inGame + 192); Require(Link(bridge) == bridgeClass, "The simulation bridge changed type.");
        Require(Capture(bridge + 56, 1)[0] == 0, "Spectator mode is unsupported.");
        ulong simulation = Link(bridge + 40); Require(Link(simulation) == simulationClass, "The active simulation changed type.");
        ulong dictionary = Link(simulation + 600); byte[] dictionaryBytes = Capture(dictionary, 56);
        Type(Pointer(dictionaryBytes), "System.Collections.Generic.Dictionary`2");
        int count = System.BitConverter.ToInt32(dictionaryBytes, 32), freeCount = System.BitConverter.ToInt32(dictionaryBytes, 40);
        Require(count >= 1 && count <= 64 && freeCount >= 0 && freeCount < count && count - freeCount == 1 && System.BitConverter.ToUInt64(dictionaryBytes, 48) == 0,
            "Expected one live cash manager with the default key comparer, within 64 initialized dictionary slots.");
        ulong entries = Pointer(dictionaryBytes, 24); byte[] entryBytes = Capture(entries, 32 + count * 24);
        Type(Pointer(entryBytes), "Entry[]");
        ulong capacity = System.BitConverter.ToUInt64(entryBytes, 24);
        Require(System.BitConverter.ToUInt64(entryBytes, 16) == 0 && capacity >= (ulong)count && capacity <= 1024, "Invalid cash dictionary capacity.");
        ulong manager = 0; int liveEntries = 0; int playerKey = 0; int selectedSlot = -1;
        for (int i = 0; i < count; i++)
        {
            int at = 32 + i * 24, hash = System.BitConverter.ToInt32(entryBytes, at);
            if (hash < 0) continue;
            liveEntries++; playerKey = System.BitConverter.ToInt32(entryBytes, at + 8);
            Require(hash == (playerKey & int.MaxValue), "The cash key/hash contract changed.");
            Require(System.BitConverter.ToInt32(entryBytes, at + 4) == -1, "The only live cash entry has an unexpected collision chain.");
            selectedSlot = i;
            manager = Pointer(entryBytes, at + 16);
        }
        Require(liveEntries == 1 && manager != 0, "The cash manager key is missing or ambiguous.");
        ulong buckets = Pointer(dictionaryBytes, 16); byte[] bucketHeader = Capture(buckets, 32);
        Type(Pointer(bucketHeader), "System.Int32[]");
        Require(System.BitConverter.ToUInt64(bucketHeader, 16) == 0 && System.BitConverter.ToUInt64(bucketHeader, 24) == capacity,
            "The cash dictionary bucket capacity is inconsistent.");
        ulong bucket = (ulong)(playerKey & int.MaxValue) % capacity;
        Require(System.BitConverter.ToInt32(Capture(buckets + 32 + bucket * 4, 4)) == selectedSlot + 1,
            "The active cash key is not reachable through its dictionary bucket.");
        byte[] managerBytes = Capture(manager, 32); Type(Pointer(managerBytes), "CashManager");
        Require(managerBytes[25] == 1, "The only cash manager is not the active player.");
        var cash = ReadValue(Pointer(managerBytes, 16));
        var lives = ReadValue(Link(simulation + 656));
        var maximum = ReadValue(Link(simulation + 408));
        var shield = ReadValue(Link(simulation + 624));
        Value[] values = { cash, lives, maximum, shield };
        for (int i = 0; i < values.Length; i++)
        for (int j = i + 1; j < values.Length; j++)
            Require(!Overlaps(values[i].Address, 64, values[j].Address, 64) && !Overlaps(values[i].Buffer, 112, values[j].Buffer, 112) &&
                !Overlaps(values[i].Address, 64, values[j].Buffer, 112) && !Overlaps(values[i].Buffer, 112, values[j].Address, 64),
                "Distinct match values unexpectedly share storage.");
        Require(cash.Current >= 0 && cash.Current <= 1000000 && lives.Current >= 0 && lives.Current <= 10000 && maximum.Current >= 1 && maximum.Current <= 10000 && shield.Current >= 0 && shield.Current <= 10000,
            "The observed match values exceed this trainer's supported bounds.");
        if (operation == "inspect")
        {
            Report("cash", "Match cash", cash.Current); Report("lives", "Match lives", lives.Current); Report("shield", "Shield (read only)", shield.Current); Report("max-lives", "Maximum lives", maximum.Current);
            api.Log("External snapshot for active player key " + playerKey + ". No game code was called."); return;
        }
        double? cashTarget = null, livesTarget = null;
        if (operation == "add-cash" || operation == "set-cash")
        {
            Require(input >= 0 && input <= (operation == "add-cash" ? 100000 : 1000000), "Cash input exceeds its bounds.");
            cashTarget = operation == "add-cash" ? cash.Current + input : input;
        }
        else if (operation == "set-lives")
        {
            Require(input >= 1 && input <= 10000 && input <= maximum.Current, "Lives must be between 1 and the current maximum of " + maximum.Current + ".");
            livesTarget = input;
        }
        else
        {
            Require(lives.Current >= 1, "Resource workshop actions require a living match; they do not restart a lost game.");
            switch (operation)
            {
                case "top-up-cash":
                case "cap-cash":
                case "glass-cannon":
                    Require(input >= 0 && input <= 1000000, "Cash input exceeds its bounds.");
                    cashTarget = operation == "top-up-cash" ? System.Math.Max(cash.Current, input) : operation == "cap-cash" ? System.Math.Min(cash.Current, input) : input;
                    if (operation == "glass-cannon") livesTarget = 1;
                    break;
                case "spend-cash":
                    Require(input >= 0 && input <= 1000000, "Cash input exceeds its bounds.");
                    Require(cash.Current >= input, "There is not enough cash to pay this challenge cost. No changes applied.");
                    cashTarget = cash.Current - input;
                    break;
                case "scale-cash":
                    Require(input >= 0 && input <= 500, "Cash percentage must be between 0 and 500.");
                    cashTarget = System.Math.Floor(cash.Current * input / 100d);
                    break;
                case "heal-lives":
                case "lose-lives":
                    Require(input >= 1 && input <= 10000, "Life amount must be between 1 and 10000.");
                    livesTarget = operation == "heal-lives" ? System.Math.Min(maximum.Current, lives.Current + input) : System.Math.Max(1, lives.Current - input);
                    break;
                case "restore-lives":
                    livesTarget = maximum.Current;
                    break;
                case "percent-lives":
                    Require(input >= 1 && input <= 100, "Life percentage must be between 1 and 100.");
                    livesTarget = System.Math.Max(1, System.Math.Floor(maximum.Current * input / 100d));
                    break;
                case "rescue":
                    Require(input >= 1 && input <= 10000 && secondaryInput >= 0 && secondaryInput <= 1000000, "Rescue threshold or cash reserve exceeds its bounds.");
                    if (lives.Current > input)
                    {
                        Report("cash", "Match cash", cash.Current); Report("lives", "Match lives", lives.Current);
                        api.Log("Rescue was not needed: current lives are above the selected threshold. No changes applied."); return;
                    }
                    livesTarget = maximum.Current; cashTarget = System.Math.Max(cash.Current, secondaryInput);
                    break;
                case "buy-lives":
                case "sell-lives":
                    Require(input >= 1 && input <= 10000 && secondaryInput >= 1 && secondaryInput <= 10000, "Trade amount and cash price per life must be between 1 and 10000.");
                    // Whole lives only. Charge/reward the amount actually transferred,
                    // not an amount discarded by the maximum or one-life floor.
                    double traded = System.Math.Min(input, System.Math.Floor(operation == "buy-lives" ? System.Math.Max(0, maximum.Current - lives.Current) : System.Math.Max(0, lives.Current - 1)));
                    double payment = traded * secondaryInput;
                    Require(operation != "buy-lives" || cash.Current >= payment, "There is not enough cash to buy these lives. No changes applied.");
                    livesTarget = operation == "buy-lives" ? lives.Current + traded : lives.Current - traded;
                    cashTarget = operation == "buy-lives" ? cash.Current - payment : cash.Current + payment;
                    break;
            }
        }
        bool legacy = operation == "add-cash" || operation == "set-cash" || operation == "set-lives";
        if (cashTarget.HasValue && (legacy || cashTarget.Value != cash.Current))
        { Plan(cash, cashTarget.Value); PlanFlag(simulation + 360); }
        if (livesTarget.HasValue && (legacy || livesTarget.Value != lives.Current))
        {
            Require(livesTarget.Value >= 1 && livesTarget.Value <= maximum.Current, "Lives must be between 1 and the current maximum of " + maximum.Current + ".");
            Plan(lives, livesTarget.Value); PlanFlag(simulation + 361);
        }
        if (!guards.Exists(range => range.Replacement != null))
        {
            ReportTargets(); api.Log("The requested resource target is already satisfied. No changes applied."); return;
        }
        // Recovered protected-value/RNG methods, including four native inlined
        // RNG adapters and the shared seed getter. Each loaded code band must
        // match this exact build before checking every stopped RIP/active stack.
        // Unrelated game computations do not leave these values half-updated.
        var protectedCode = new TrainerStudio.Core.MemoryCodeRange[] {
            new("GameAssembly.dll", 0x60B280, 0x1420, "4FA7CF196330CF066841DC77363F3D983F968B2E289EBE1F1AD7A5C7ABDAB87B"),
            new("GameAssembly.dll", 0x2DD5910, 0x8A0, "32F595A9F08EAFA0EBB7E5A757DB6C106AC0F30FE7AD1F13249767FE0B049273"),
            new("GameAssembly.dll", 0x2DD11A0, 0x1D0, "B4FEE7A11FEAAB6EB6788946D7ED988CFDC49FC4747C3B3FC75967CA4482D045"),
            new("GameAssembly.dll", 0x4C0EA0, 0x10, "EE44119519540C38594F6C065972E87925839BA2D45C60EC0E74638580EDD4B0")
        };
        Require(protectedCode.Length > 0, "Executable-section guards are missing.");
        var result = api.CompareWrite(new TrainerStudio.Core.MemoryCompareWriteRequest(guards, ForbiddenCodeRanges: protectedCode));
        Require(result.Applied, result.Message + " No automatic retry was performed.");
        // The broker verified all replacement bytes while stopped. Do not
        // reinterpret a later game update as failure or repeat the operation.
        ReportTargets();
        api.Log("Verified external resource action: " + operation + ". All requested cash/life changes used one guarded transaction. Game event/statistic callbacks were not invoked.");

        void PlanFlag(ulong flag)
        {
            byte[] previousFlag = Capture(flag, 1); Require(previousFlag[0] <= 1, "Invalid match change flag.");
            Patch(flag, previousFlag, new byte[] { 1 });
        }
        void ReportTargets()
        {
            if (cashTarget.HasValue) Report("cash", "Match cash", cashTarget.Value);
            if (livesTarget.HasValue) Report("lives", "Match lives", livesTarget.Value);
        }
    }
}
