using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public class ScanOptionsTests
{
    [Fact]
    public void ModuleAndAddressFiltersIntersectAndPreserveScanSettings()
    {
        var request = ScanOptions.Create(ValueKind.Float32, ScanComparison.Unknown, "", "0x1080", "0x1400", "123", false, true, new("game", "game.dll", 0x1000, 0x200));
        Assert.Equal(0x1080UL, request.StartAddress); Assert.Equal(0x1200UL, request.EndAddress);
        Assert.Equal(123, request.MaximumResults); Assert.False(request.Aligned); Assert.True(request.WritableOnly);
    }
    [Theory]
    [InlineData("0x1300", "0", "100")]
    [InlineData("100", "99", "100")]
    [InlineData("0", "0", "0")]
    [InlineData("0", "0", "5000001")]
    public void InvalidOrDisjointRangesCannotStartAScan(string start, string end, string limit) => Assert.Throws<ArgumentException>(() =>
        ScanOptions.Create(ValueKind.Int32, ScanComparison.Exact, "100", start, end, limit, true, true, new("game", "game.dll", 0x1000, 0x200)));
}
