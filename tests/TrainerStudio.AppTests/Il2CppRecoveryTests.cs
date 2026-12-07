using System.IO;
using System.Security.Cryptography;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class Il2CppRecoveryTests
{
    [Fact]
    public async Task ChangedBinaryOrMetadataCannotSupplyAnOldType()
    {
        using var files = new Files();
        var snapshot = files.Snapshot();
        await Il2CppRecovery.VerifyAsync(snapshot);
        await File.WriteAllTextAsync(files.Metadata, "replacement metadata");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppRecovery.RecoverTypeAsync(snapshot, 4));
        Assert.Contains("metadata changed after selection", error.Message);
        await File.WriteAllTextAsync(files.Metadata, "metadata");
        await File.WriteAllTextAsync(files.Binary, "replacement binary");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppRecovery.VerifyAsync(snapshot));
    }

    [Fact]
    public async Task UnknownTypeCannotStartAParser()
    {
        using var files = new Files();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppRecovery.RecoverTypeAsync(files.Snapshot(), 999));
    }

    [Theory]
    [InlineData("")]
    [InlineData("6000.3")]
    [InlineData("6000.3.23f1 --plugin malicious")]
    [InlineData("../../6000.3.23f1")]
    public async Task UnityVersionIsAValueRatherThanExecutableArguments(string version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Il2CppRecovery.LoadAsync("not-a-file", "not-a-file", version));
    }

    [Fact]
    public void DuplicateTypesOrUnknownImagesAreRejected()
    {
        using var files = new Files();
        var catalog = files.Snapshot().Catalog;
        Il2CppRecovery.ValidateCatalog(catalog);
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateCatalog(catalog with { Types = [catalog.Types[0], catalog.Types[0]] }));
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateCatalog(catalog with { Images = [] }));
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateCatalog(catalog with { Images = [catalog.Images[0], catalog.Images[0]] }));
    }

    [Fact]
    public void DetailMustBelongToExactTypeAndHaveUniqueMemberIdentities()
    {
        using var files = new Files();
        var summary = files.Snapshot().Catalog.Types[0];
        var detail = Detail();
        Il2CppRecovery.ValidateType(detail, summary);
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateType(detail with { FullName = "Other.Player" }, summary));
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateType(detail with { Fields = [detail.Fields[0], detail.Fields[0]] }, summary));
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateType(detail with { Fields = [detail.Fields[0] with { Offset = -1 }] }, summary));
        Assert.Throws<InvalidDataException>(() => Il2CppRecovery.ValidateType(detail with { Methods = [detail.Methods[0], detail.Methods[0]] }, summary));
    }

    [Fact]
    public void ReferenceSchemaDistinguishesLayoutsFromNativeMethodRvasAndOriginalSource()
    {
        using var files = new Files();
        var snapshot = files.Snapshot();
        string text = Il2CppRecovery.FormatType(snapshot, Detail());
        Assert.Contains("NOT module RVAs or live addresses", text);
        Assert.Contains("not original C#", text);
        Assert.Contains("instance layout offset 0x28", text);
        Assert.Contains("static storage offset 0x8", text);
        Assert.Contains("native RVA 0x1234", text);
        Assert.Contains(snapshot.Catalog.BinarySha256, text);
        Assert.Contains(snapshot.Catalog.MetadataSha256, text);
        Assert.Contains("fixture warning", text);
    }

    [Fact]
    public void UnityVersionDetectionReadsOnlyABoundedAssetHeader()
    {
        using var files = new Files();
        string data = Path.Combine(files.Root, "Game_Data"); Directory.CreateDirectory(data);
        var header = new byte[256]; System.Text.Encoding.ASCII.GetBytes("6000.3.23f1").CopyTo(header, 0x14);
        File.WriteAllBytes(Path.Combine(data, "globalgamemanagers"), header);
        Assert.Equal("6000.3.23f1", Il2CppRecovery.DetectUnityVersion(files.Binary));
        File.WriteAllBytes(Path.Combine(data, "globalgamemanagers"), [1, 2, 3]);
        Assert.Equal("", Il2CppRecovery.DetectUnityVersion(files.Binary));
    }

    [Fact]
    public async Task CancelledRequestsNeverNeedAWorkerOrReplay()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Il2CppRecovery.RunWorkerAsync(new("missing.dll", "missing.dat", "6000.3.23f1"), cancellation.Token, "missing.exe"));
    }

    [Fact]
    public async Task RealWorkerReportsBadInputsWithoutLoadingTargetCode()
    {
        using var files = new Files();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppRecovery.RunWorkerAsync(new(files.Binary, files.Metadata, "6000.3.23f1")));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    private static Il2CppRecoveredType Detail() => new(4, "Game.Player", "Assembly-CSharp.dll",
        [new(0, "Health", "System.Single", 40, false, false, false, ValueKind.Float32), new(1, "Current", "Game.Player", 8, true, true, false, null)],
        [new(1, "Adjust", "System.Void Adjust(System.Single value)", 0x06000001, 0x1234)], ["fixture warning"]);

    private sealed class Files : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "TrainerStudio-Il2CppBroker-" + Guid.NewGuid().ToString("N"));
        public string Binary => Path.Combine(Root, "GameAssembly.dll");
        public string Metadata => Path.Combine(Root, "global-metadata.dat");
        public Files() { Directory.CreateDirectory(Root); File.WriteAllText(Binary, "binary fixture"); File.WriteAllText(Metadata, "metadata"); }
        public Il2CppRecoverySnapshot Snapshot() => new(Binary, Metadata,
            new(Hash(Binary), Hash(Metadata), "6000.3.23f1", 39, [new(0, "Assembly-CSharp.dll")], [new(4, 0, "Game", "Player", "Game.Player")], []));
        private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        public void Dispose() => Directory.Delete(Root, true);
    }
}
