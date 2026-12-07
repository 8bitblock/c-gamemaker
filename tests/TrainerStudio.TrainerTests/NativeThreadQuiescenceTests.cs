using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeThreadQuiescenceTests
{
    [Fact]
    public void FindsReturnAddressesAtBothEndsAndDeepInActiveStack()
    {
        (ulong, ulong)[] ranges = [(0x1000, 0x1100), (0x7000, 0x8000)];
        foreach (ulong value in new ulong[] { 0x1000, 0x1001, 0x1100, 0x7001, 0x8000 })
        {
            byte[] stack = new byte[65536];
            BitConverter.GetBytes(value).CopyTo(stack, stack.Length - 8);
            Assert.True(NativeThreadQuiescence.ContainsReturnAddress(stack, ranges));
        }
    }

    [Fact]
    public void RejectsOnlyAlignedCompleteProtectedPointers()
    {
        (ulong, ulong)[] ranges = [(0x1000, 0x1100)];
        byte[] stack = new byte[32];
        BitConverter.GetBytes(0x1101UL).CopyTo(stack, 0);
        BitConverter.GetBytes(0x0FFFUL).CopyTo(stack, 8);
        Assert.False(NativeThreadQuiescence.ContainsReturnAddress(stack, ranges));
        Assert.False(NativeThreadQuiescence.ContainsReturnAddress(new byte[7], ranges));
        Assert.False(NativeThreadQuiescence.ContainsReturnAddress(stack, []));
        BitConverter.GetBytes(0x1050UL).CopyTo(stack, 16);
        Assert.True(NativeThreadQuiescence.ContainsReturnAddress(stack, ranges));
    }
    [Fact]
    public void DiagnosticLocationReportsTheFirstCompleteProtectedValueAndItsStackOffset()
    {
        byte[] stack = new byte[40];
        BitConverter.GetBytes(0x1080UL).CopyTo(stack, 16);
        BitConverter.GetBytes(0x1090UL).CopyTo(stack, 24);
        Assert.True(NativeThreadQuiescence.TryFindReturnAddress(stack, [(0x1000UL, 0x1100UL)], out ulong address, out int offset));
        Assert.Equal(0x1080UL, address); Assert.Equal(16, offset);
        Assert.False(NativeThreadQuiescence.TryFindReturnAddress(stack, [(0x2000UL, 0x2100UL)], out address, out offset));
        Assert.Equal(0UL, address); Assert.Equal(-1, offset);
    }
}
