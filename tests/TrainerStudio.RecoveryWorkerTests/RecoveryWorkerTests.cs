using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.RecoveryWorker;
using Xunit;

namespace TrainerStudio.RecoveryWorkerTests;

public sealed class RecoveryWorkerTests
{
    [Fact]
    public async Task RequestReaderAcceptsOneStrictUtf8LineAndEnforcesByteLimit()
    {
        Assert.Equal("{\"name\":\"café\"}", await RequestReader.ReadAsync(new MemoryStream("{\"name\":\"café\"}\nignored"u8.ToArray())));
        Assert.Equal(new string('a', RequestReader.MaximumBytes), await RequestReader.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(new string('a', RequestReader.MaximumBytes)))));
        await Assert.ThrowsAsync<ArgumentException>(() => RequestReader.ReadAsync(new MemoryStream(new byte[RequestReader.MaximumBytes + 1])));
        await Assert.ThrowsAsync<ArgumentException>(() => RequestReader.ReadAsync(new MemoryStream()));
        await Assert.ThrowsAsync<DecoderFallbackException>(() => RequestReader.ReadAsync(new MemoryStream([0xff, 0xfe])));
    }

    [Fact]
    public void DiagnosticsAndStringBoundsNeverGrowBeyondTheirLimit()
    {
        using var destination = new StringWriter();
        using var writer = new BoundedDiagnosticWriter(destination, 12);
        writer.Write("12345678"); writer.Write('9'); writer.Write("abcdef");
        for (int i = 0; i < 100; i++) writer.Write('x');
        Assert.Equal("123456789abc", destination.ToString());
        Assert.Equal("a…", RecoveryEngine.Bounded("abc", 2));
        Assert.Equal("…", RecoveryEngine.Bounded("abc", 1));
        Assert.Equal("", RecoveryEngine.Bounded("abc", 0));
        Assert.Equal(16_384, RecoveryEngine.Bounded(new string('x', 20_000), 16_384).Length);
    }

    [Fact]
    public void Metadata39HeaderChecksEverySectionRangeAndDeclaredTableLimits()
    {
        byte[] valid = MetadataHeader();
        Assert.Equal(39, RecoveryEngine.ValidateMetadataHeader(valid));
        var truncated = valid[..^1];
        Assert.Throws<InvalidDataException>(() => RecoveryEngine.ValidateMetadataHeader(truncated));
        byte[] badMagic = (byte[])valid.Clone(); badMagic[0] = 0;
        Assert.Throws<InvalidDataException>(() => RecoveryEngine.ValidateMetadataHeader(badMagic));
        byte[] unsupported = (byte[])valid.Clone(); BinaryPrimitives.WriteInt32LittleEndian(unsupported.AsSpan(4), 40);
        Assert.Throws<NotSupportedException>(() => RecoveryEngine.ValidateMetadataHeader(unsupported));
        foreach (int section in new[] { 0, 19, 30 })
        {
            var outside = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(outside.AsSpan(8 + section * 12), valid.Length);
            BinaryPrimitives.WriteInt32LittleEndian(outside.AsSpan(12 + section * 12), 1);
            Assert.Throws<InvalidDataException>(() => RecoveryEngine.ValidateMetadataHeader(outside));
            var withinHeader = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(withinHeader.AsSpan(8 + section * 12), 1);
            BinaryPrimitives.WriteInt32LittleEndian(withinHeader.AsSpan(12 + section * 12), 1);
            Assert.Throws<InvalidDataException>(() => RecoveryEngine.ValidateMetadataHeader(withinHeader));
        }
        foreach (int section in new[] { 5, 10, 11, 19 })
        {
            var tooMany = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(tooMany.AsSpan(16 + section * 12), section == 19 ? RecoveryEngine.MaximumTypes + 1 : RecoveryEngine.MaximumMembers + 1);
            Assert.Throws<InvalidDataException>(() => RecoveryEngine.ValidateMetadataHeader(tooMany));
        }
    }

    [Theory]
    [InlineData("System.Int64", ValueKind.Int64)]
    [InlineData("System.UInt64", ValueKind.UInt64)]
    [InlineData("System.Single", ValueKind.Float32)]
    [InlineData("System.Double", ValueKind.Float64)]
    public void NumericMetadataKeepsExactScalarWidth(string name, ValueKind expected) => Assert.Equal(expected, RecoveryEngine.NumericKind(name));

    [Theory]
    [InlineData("System.Double[]")]
    [InlineData("Assets.Scripts.Utils.KonFuze")]
    [InlineData("System.Boolean")]
    [InlineData("Some.Enum")]
    public void NonScalarAndProtectedTypesAreNotAdvertisedAsNumericStorage(string name) => Assert.Null(RecoveryEngine.NumericKind(name));

    [Fact]
    public void SnapshotsAndExpectedHashesRejectReplacedInputsBeforeParserInitialization()
    {
        string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.RecoveryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "input.bin");
            byte[] original = MetadataHeader(); File.WriteAllBytes(path, original);
            byte[] snapshot = RecoveryEngine.Snapshot(path);
            string hash = Convert.ToHexString(SHA256.HashData(snapshot));
            File.WriteAllBytes(path, new byte[original.Length]);
            Assert.Equal(original, snapshot);
            RecoveryEngine.RequireHash(hash.ToLowerInvariant(), hash, "metadata");
            Assert.Throws<ArgumentException>(() => RecoveryEngine.RequireHash("no hash", hash, "metadata"));
            Assert.Throws<InvalidOperationException>(() => RecoveryEngine.Recover(new(path, path, "6000.3.23f1", ExpectedMetadataSha256: hash)));
            Assert.Throws<ArgumentException>(() => RecoveryEngine.Snapshot("relative.bin"));
            File.WriteAllBytes(path, [0]);
            Assert.Throws<InvalidDataException>(() => RecoveryEngine.Snapshot(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void InvalidMetadataIsReportedBeforeOpeningTheNativeAssembly()
    {
        string metadata = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(metadata, new byte[8]);
            var request = new Il2CppRecoveryRequest(metadata + ".missing", metadata, "6000.3.23f1");
            Assert.Contains("metadata header", Assert.Throws<InvalidDataException>(() => RecoveryEngine.Recover(request)).Message);
        }
        finally { File.Delete(metadata); }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"unknownProperty\":1}")]
    [InlineData("null")]
    [InlineData("not JSON")]
    public async Task DisposableProcessReturnsOneFailureDocumentWithoutLibraryNoiseOnStdout(string request)
    {
        var run = await RunWorkerAsync(request);
        Assert.Equal(1, run.ExitCode);
        var response = JsonSerializer.Deserialize<Il2CppRecoveryResponse>(run.Output, JsonDefaults.Options)!;
        Assert.False(response.Success); Assert.False(string.IsNullOrWhiteSpace(response.Error));
        Assert.Null(response.Catalog); Assert.Null(response.Type);
        Assert.InRange(run.Diagnostics.Length, 0, 65536);
    }

    [InstalledIl2CppFact]
    public async Task ActualMetadata39CatalogAndKnownLayoutsRecoverOnlyFromInstalledFiles()
    {
        string directory = Environment.GetEnvironmentVariable("TRAINER_STUDIO_IL2CPP_FIXTURE")!;
        string binary = Path.Combine(directory, "GameAssembly.dll"), metadata = Path.Combine(directory, "BloonsTD6_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        const string binaryHash = "CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C";
        const string metadataHash = "FE394723C3FAC17693C519526ECA172B7A8BA400CE05D6CD9600670D97A8F3F9";
        var request = new Il2CppRecoveryRequest(binary, metadata, "6000.3.23f1", ExpectedBinarySha256: binaryHash, ExpectedMetadataSha256: metadataHash);
        var catalogRun = await RunWorkerAsync(JsonSerializer.Serialize(request, JsonDefaults.Options));
        Assert.Equal(0, catalogRun.ExitCode);
        var catalog = JsonSerializer.Deserialize<Il2CppRecoveryResponse>(catalogRun.Output, JsonDefaults.Options)!.Catalog!;
        Assert.Equal(39, catalog.MetadataVersion); Assert.Equal(29_369, catalog.Types.Count); Assert.Equal(118, catalog.Images.Count);
        Assert.Equal(binaryHash, catalog.BinarySha256); Assert.Equal(metadataHash, catalog.MetadataSha256);
        Assert.Contains(catalog.Warnings, warning => warning.Contains("No target code was executed", StringComparison.Ordinal));
        foreach (var entry in new[]
        {
            (Name: "Assets.Scripts.Unity.UI_New.InGame.InGame", Field: "bridge", Offset: 192, Method: "Update", Rva: 0xA8E250UL),
            (Name: "Assets.Scripts.Unity.Bridge.UnityToSimulation", Field: "simulation", Offset: 40, Method: "GetCash", Rva: 0x1587AB0UL),
            (Name: "Assets.Scripts.Utils.KonFuze", Field: "honey", Offset: 40, Method: "", Rva: 0UL)
        })
        {
            var selected = Assert.Single(catalog.Types, type => type.FullName == entry.Name);
            var detailRun = await RunWorkerAsync(JsonSerializer.Serialize(request with { TypeIndex = selected.Index }, JsonDefaults.Options));
            Assert.Equal(0, detailRun.ExitCode);
            var response = JsonSerializer.Deserialize<Il2CppRecoveryResponse>(detailRun.Output, JsonDefaults.Options)!;
            Assert.Equal(binaryHash, response.Catalog!.BinarySha256);
            Assert.Equal(entry.Name, response.Type!.FullName);
            var field = Assert.Single(response.Type.Fields, field => field.Name == entry.Field);
            Assert.Equal(entry.Offset, field.Offset); Assert.False(field.IsStatic);
            if (entry.Method.Length != 0) Assert.Equal(entry.Rva, Assert.Single(response.Type.Methods, method => method.Name == entry.Method).Rva);
            else Assert.Equal(ValueKind.Float64, field.NumericKind);
        }
        var changed = await RunWorkerAsync(JsonSerializer.Serialize(request with { TypeIndex = 688, ExpectedMetadataSha256 = new string('0', 64) }, JsonDefaults.Options));
        Assert.Equal(1, changed.ExitCode);
        Assert.Contains("changed after selection", JsonSerializer.Deserialize<Il2CppRecoveryResponse>(changed.Output, JsonDefaults.Options)!.Error);
    }

    private static byte[] MetadataHeader()
    {
        var bytes = new byte[8 + 31 * 12];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0xFAB11BAF);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 39);
        return bytes;
    }

    private static async Task<(int ExitCode, string Output, string Diagnostics)> RunWorkerAsync(string request)
    {
        string assembly = typeof(RecoveryEngine).Assembly.Location;
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(assembly); start.Environment["DOTNET_GCHeapHardLimit"] = "80000000";
        using var process = Process.Start(start)!;
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(), diagnostic = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(request); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return (process.ExitCode, await output, await diagnostic);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
}

public sealed class InstalledIl2CppFactAttribute : FactAttribute
{
    public InstalledIl2CppFactAttribute()
    {
        string? directory = Environment.GetEnvironmentVariable("TRAINER_STUDIO_IL2CPP_FIXTURE");
        if (string.IsNullOrWhiteSpace(directory)) Skip = "Set TRAINER_STUDIO_IL2CPP_FIXTURE to the supported offline BloonsTD6 installation to validate real metadata39 recovery.";
    }
}
