namespace BloonsTD6.External.Analysis;

// A file-analysis model, not a process writer. Only validated for the SHA-256
// pinned by Program.cs. It proves stored-value consistency, not live quiescence.
internal sealed record KonFuzeSnapshot(long IndexSeed, long EncryptionSeedAtLastSet, long EncryptionCurrentSeed,
    double Honey, double Pot, double[] Buffer);
internal sealed record KonFuzeUpdatePlan(int Index, int Offset, double Before, double EncodedBefore,
    double PotBefore, double HoneyAfter, double PotAfter, double EncodedAfter)
{
    internal IReadOnlyList<KonFuzeMutation> Mutations =>
    [
        new("buffer", 32 + Index * 8, EncodedBefore, EncodedAfter),
        new("object", 40, Before, HoneyAfter),
        new("object", 48, PotBefore, PotAfter)
    ];
}
internal sealed record KonFuzeMutation(string Base, int RelativeOffset, double Expected, double Desired);

internal static class KonFuzeInvariant
{
    internal const long Modulus = 2_147_483_647;
    internal const int Multiplier = 16_807;
    internal static long Next(long seed)
    {
        if (seed < 1 || seed >= Modulus) throw new ArgumentOutOfRangeException(nameof(seed), "An established KonFuze seed must be in 1..2147483646.");
        return seed * Multiplier % Modulus;
    }
    internal static int Offset(long advancedSeed) => checked((int)(advancedSeed % 999_999)) + 99_999;

    internal static KonFuzeUpdatePlan Plan(KonFuzeSnapshot snapshot, double target)
    {
        if (!double.IsFinite(target) || target != Math.Truncate(target) || target < 0 || target > 1_000_000_000)
            throw new ArgumentOutOfRangeException(nameof(target), "This proof model accepts exact nonnegative integer targets up to one billion.");
        if (snapshot.Buffer.Length != 10 || !double.IsFinite(snapshot.Honey) || !double.IsFinite(snapshot.Pot))
            throw new InvalidOperationException("The captured KonFuze object is not a finite ten-slot value.");
        _ = Next(snapshot.IndexSeed);
        int index = checked((int)(snapshot.IndexSeed % 10));
        long firstEncryptionSeed = Next(snapshot.EncryptionSeedAtLastSet), seed = firstEncryptionSeed;
        int offset = Offset(firstEncryptionSeed);
        double encoded = snapshot.Buffer[index];
        if (!double.IsFinite(encoded) || encoded - offset != snapshot.Honey)
            throw new InvalidOperationException("The existing encoded slot and honey do not agree; do not modify this state.");
        for (int i = 0; i < 10; i++)
        {
            if (i == index) continue;
            seed = Next(seed);
            if (snapshot.Buffer[i] != Offset(seed)) throw new InvalidOperationException("The captured decoy sequence does not match the stored encryption seed.");
        }
        if (snapshot.EncryptionCurrentSeed != firstEncryptionSeed && snapshot.EncryptionCurrentSeed != seed)
            throw new InvalidOperationException("The encryption RNG is not at a completed read/write state.");
        double after = target + offset;
        if (!double.IsFinite(after) || after - offset != target)
            throw new InvalidOperationException("The requested value cannot survive the native add/subtract encoding exactly.");
        return new(index, offset, snapshot.Honey, encoded, snapshot.Pot, target, snapshot.Honey, after);
    }

    private static KonFuzeSnapshot CompletedWrite(long indexSeed, long encryptionSeed, double value, double previous)
    {
        int index = (int)(indexSeed % 10);
        long seed = Next(encryptionSeed);
        double encoded = value + Offset(seed);
        var buffer = new double[10];
        for (int i = 0; i < 10; i++)
        {
            if (i == index) buffer[i] = encoded;
            else { seed = Next(seed); buffer[i] = Offset(seed); }
        }
        return new(indexSeed, encryptionSeed, seed, value, previous, buffer);
    }

    // Independent transcription of the exact imul/magic-division sequence at
    // GameAssembly RVA 0x2DD5B50. This never executes any game instruction.
    private static long DecodedNativeNext(long seed)
    {
        long multiplied = unchecked(seed * 0x41A7);
        long high = (long)(((Int128)unchecked((long)0x8000000100000003UL) * multiplied) >> 64);
        long quotient = unchecked(high + multiplied) >> 30;
        quotient = unchecked(quotient + (long)((ulong)quotient >> 63));
        long subtracted = unchecked(quotient * 0x7FFFFFFF);
        long remainder = unchecked(multiplied - subtracted);
        return remainder >= 0 ? remainder : unchecked(-remainder);
    }

    internal static string RunSelfTests()
    {
        int assertions = 0;
        void Require(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
        void Reject(Action action, string message)
        {
            bool rejected = false;
            try { action(); } catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException) { rejected = true; }
            Require(rejected, message);
        }
        foreach (long seed in new long[] { 1, 2, 16807, 104404710, 1845626883, Modulus - 2, Modulus - 1 })
            Require(Next(seed) == DecodedNativeNext(seed), "Decoded seed transition differs from the proposed LCG.");
        var random = new Random(27102026);
        for (int i = 0; i < 100_000; i++)
        {
            long seed = random.NextInt64(1, Modulus);
            Require(Next(seed) == DecodedNativeNext(seed), "Decoded seed transition differs from the proposed LCG.");
        }
        for (int index = 0; index < 10; index++)
        {
            var original = CompletedWrite(123456780 + index, 104404710, 1155, 1154);
            var plan = Plan(original, 1255);
            Require(plan.Index == index && plan.EncodedAfter - plan.Offset == 1255 && plan.PotAfter == 1155, "Candidate does not preserve the read equation/history.");
            Require(plan.Mutations.Count == 3 && plan.Mutations[0].RelativeOffset == 32 + index * 8 && plan.Mutations[1].RelativeOffset == 40 && plan.Mutations[2].RelativeOffset == 48,
                "The plan must describe exactly the encoded slot, honey and history writes.");
            double[] changed = (double[])original.Buffer.Clone(); changed[index] = plan.EncodedAfter;
            var updated = original with { Buffer = changed, Honey = plan.HoneyAfter, Pot = plan.PotAfter };
            Require(Plan(updated, 200).Before == 1255, "Post-update state failed the full verifier.");
            Require(original.Buffer.Where((_, i) => i != index).SequenceEqual(changed.Where((_, i) => i != index)), "A decoy slot changed.");
            var readCompleted = updated with { EncryptionCurrentSeed = Next(updated.EncryptionSeedAtLastSet) };
            Require(Plan(readCompleted, 200).Before == 1255, "A completed native read should preserve the invariant.");
            Reject(() => Plan(original with { Honey = 1255 }, 200), "Changing only honey was accepted.");
            double[] wrong = (double[])original.Buffer.Clone(); wrong[(index + 1) % 10]++;
            Reject(() => Plan(original with { Buffer = wrong }, 200), "An inconsistent decoy buffer was accepted.");
            Reject(() => Plan(original with { EncryptionSeedAtLastSet = 0 }, 200), "A zero seed was accepted.");
            Reject(() => Plan(original with { EncryptionCurrentSeed = -1 }, 200), "An incomplete/invalid RNG state was accepted.");
        }
        var sample = CompletedWrite(123456789, 104404710, 1155, 1154);
        foreach (double target in new[] { double.NaN, double.PositiveInfinity, -1, 0.1, 1_000_000_001 })
            Reject(() => Plan(sample, target), "An unsupported target was accepted.");
        return $"{assertions} offline assertions passed. Native integer-transition transcription and all ten slot layouts agree; no live concurrency or process-write claim is made.";
    }
}
