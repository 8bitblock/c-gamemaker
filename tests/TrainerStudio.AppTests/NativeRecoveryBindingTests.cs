using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class NativeRecoveryBindingTests
{
    [Fact]
    public async Task SameByteExternalCopyBindsOnlyToTheUniqueSelectedGameModule()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var (executable, module) = InstallGameCopy(fixture);
        var bound = await NativeRecoveryBinding.ResolveAsync(executable, binary);
        Assert.Equal(module, bound.Path); Assert.Equal(binary.Module, bound.Module); Assert.Equal(binary.Sha256, bound.Sha256);
        string otherGame = Path.Combine(fixture.Directory, "other-game"); Directory.CreateDirectory(otherGame);
        string otherExe = Path.Combine(otherGame, "Other.exe"); await File.WriteAllBytesAsync(otherExe, [1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync(otherExe, binary));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync("relative.exe", binary));
    }

    [Fact]
    public async Task ChangedSourceChangedGameCopyAndDuplicateModuleNamesRejectBinding()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var (executable, module) = InstallGameCopy(fixture);
        byte[] modified = (byte[])fixture.Bytes.Clone(); modified[0xA08] = 99;
        await File.WriteAllBytesAsync(module, modified);
        Assert.Contains("differs", (await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync(executable, binary))).Message);
        File.Copy(fixture.Path, module, overwrite: true);
        string duplicate = Path.Combine(Path.GetDirectoryName(executable)!, "plugins"); Directory.CreateDirectory(duplicate);
        File.Copy(fixture.Path, Path.Combine(duplicate, binary.Module));
        Assert.Contains("Multiple", (await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync(executable, binary))).Message);
        File.Delete(Path.Combine(duplicate, binary.Module));
        await File.WriteAllBytesAsync(fixture.Path, modified);
        Assert.Contains("changed", (await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync(executable, binary))).Message);
    }

    [Fact]
    public async Task RenamedSnapshotAndIncompleteFolderInventoryCannotProduceBinding()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var (executable, _) = InstallGameCopy(fixture);
        string renamed = Path.Combine(fixture.Directory, "renamed.dll"); File.Copy(fixture.Path, renamed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync(executable, binary with { Path = renamed }));
        string nested = Path.GetDirectoryName(executable)!;
        for (int index = 0; index <= NativeRecoveryBinding.MaximumDepth; index++)
        {
            nested = Path.Combine(nested, "nested"); Directory.CreateDirectory(nested);
        }
        Assert.Contains("bounds", (await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ResolveAsync(executable, binary))).Message);
    }

    [Fact]
    public async Task ReadOnlyDataAllowsWatchWhileButtonsAndWritableHelperSeedsRequireWritableData()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var watch = Draft(binary, ControlKind.Watch, 0x2280);
        var observed = await NativeRecoveryBinding.ValidateRecipeAsync(binary, watch);
        Assert.False(observed.CanWrite); Assert.Equal(4, observed.Size); Assert.Equal(".rdata", observed.Section);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, watch, helper: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, watch with { Kind = ControlKind.Button }));
        var writable = await NativeRecoveryBinding.ValidateRecipeAsync(binary, Draft(binary, ControlKind.Button, 0x3008), helper: true);
        Assert.True(writable.CanWrite); Assert.Equal("2A000000", writable.BytesHex);
        var unbacked = await NativeRecoveryBinding.ValidateRecipeAsync(binary, Draft(binary, ControlKind.Button, 0x3200));
        Assert.False(unbacked.IsFileBacked); Assert.Empty(unbacked.BytesHex);
    }

    [Theory]
    [InlineData(true, 8)]
    [InlineData(false, 4)]
    public async Task PointerChainChecksOnlyTheReadOnlyRootUsingNativePointerWidth(bool x64, int width)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture(x64);
        fixture.Bytes.AsSpan(0x900, 8).Fill(0xff); fixture.Save();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var draft = Draft(binary, ControlKind.Button, 0x2300) with
        {
            ValueKind = ValueKind.UInt8,
            Recipe = new() { Kind = AddressKind.PointerChain, Module = binary.Module, Offset = 0x2300, PointerOffsets = [0x1234, 0x20] }
        };
        var root = await NativeRecoveryBinding.ValidateRecipeAsync(binary, draft, helper: true);
        Assert.Equal(width, root.Size); Assert.False(root.CanWrite); Assert.Equal(new string('F', width * 2), root.BytesHex);
        // All-bits-set is deliberately not a valid live pointer: this operation must
        // inspect only the file-backed root and never dereference the supplied chain.
        var nearEnd = draft with { Recipe = draft.Recipe with { Offset = 0x23FC } };
        if (x64) await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, nearEnd));
        else Assert.Equal(4, (await NativeRecoveryBinding.ValidateRecipeAsync(binary, nearEnd)).Size);
    }

    [Theory]
    [InlineData(0x1000)]
    [InlineData(0x33FF)]
    [InlineData(0x200)]
    [InlineData(0xFFFFFFFFL)]
    public async Task CodeHeadersAndScalarSpansCrossingSectionBoundsAreRejected(long offset)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, Draft(binary, ControlKind.Watch, offset)));
    }

    [Fact]
    public async Task InvalidDraftShapesAndStaleFileContentCannotEscapeRecipeValidation()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var good = Draft(binary, ControlKind.Watch, 0x3008);
        TrainerControl[] invalid =
        [
            good with { Kind = ControlKind.Script }, good with { ValueKind = (ValueKind)500 },
            good with { Name = "bad\nname" }, good with { Name = "" },
            good with { Recipe = good.Recipe with { Kind = AddressKind.Absolute } },
            good with { Recipe = good.Recipe with { Module = "other.dll" } },
            good with { Recipe = good.Recipe with { Offset = -1 } },
            good with { Recipe = good.Recipe with { Address = 123 } },
            good with { Recipe = good.Recipe with { SessionId = Guid.NewGuid() } },
            good with { Recipe = good.Recipe with { PointerOffsets = [1] } },
            good with { Recipe = good.Recipe with { Kind = AddressKind.PointerChain } },
            good with { Recipe = good.Recipe with { Kind = AddressKind.PointerChain, PointerOffsets = Enumerable.Repeat(0L, 33).ToList() } }
        ];
        foreach (var draft in invalid) await Assert.ThrowsAsync<ArgumentException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, draft));
        await Assert.ThrowsAsync<FormatException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, good with { Kind = ControlKind.Button, Value = "not a number" }));
        fixture.Bytes[0xA08] = 100; fixture.Save();
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, good));
    }

    [Fact]
    public async Task CanceledBindingAndRecipeChecksReturnWithoutScanningOrInspecting()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var (executable, _) = InstallGameCopy(fixture);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeRecoveryBinding.ResolveAsync(executable, binary, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeRecoveryBinding.ValidateRecipeAsync(binary, Draft(binary, ControlKind.Watch, 0x3008), cancellation: cancellation.Token));
    }

    private static TrainerControl Draft(NativeBinarySnapshot binary, ControlKind kind, long offset) => new()
    {
        Name = "Recovered value", Kind = kind, ValueKind = ValueKind.Int32, Value = "50",
        Recipe = new() { Kind = AddressKind.ModuleOffset, Module = binary.Module, Offset = offset }
    };

    private static (string Executable, string Module) InstallGameCopy(NativeBinaryRecoveryTests.NativeFixture fixture)
    {
        string directory = Path.Combine(fixture.Directory, "game"); Directory.CreateDirectory(directory);
        string executable = Path.Combine(directory, "Game.exe"), module = Path.Combine(directory, Path.GetFileName(fixture.Path));
        File.WriteAllBytes(executable, [1, 2, 3, 4]); File.Copy(fixture.Path, module);
        return (executable, module);
    }
}
