using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class EnfusionNativeHelperTests
{
    [Fact]
    public void RegistrationInstructionsBindNamesToWrappersAndConstructorBackedTypes()
    {
        using var fixture = Fixture();
        var catalog = EnfusionNativeDiscovery.InspectRegistrationMetadata(fixture.Bytes);
        var type = Assert.Single(catalog.Types);
        Assert.Equal("FixtureEntity", type.Name);
        Assert.Equal(0x1080u, type.RegistrationFunctionRva);
        var binding = Assert.Single(catalog.Bindings);
        Assert.Equal("FixtureEntity", binding.DeclaringType);
        Assert.Equal("ReadValue", binding.Name);
        Assert.Equal(0x1180u, binding.WrapperRva);
        Assert.Equal(0x100Eu, binding.RegistrationRva);
        Assert.Null(binding.ScriptSignature);
        Assert.Equal(0, catalog.UnresolvedOwnerCount);
    }

    [Theory]
    [InlineData("indirect-call")]
    [InlineData("incoming-branch")]
    [InlineData("name-in-code")]
    [InlineData("wrapper-in-data")]
    [InlineData("overwritten-argument")]
    [InlineData("xchg-second-operand")]
    [InlineData("xadd-second-operand")]
    public void ClobberedArgumentsAndWrongSectionsNeverBecomeBindings(string state)
    {
        using var fixture = Fixture();
        if (state == "name-in-code") Lea(fixture, 0x1000, 8, 0x1180);
        else if (state == "wrapper-in-data") Lea(fixture, 0x1007, 9, 0x2320);
        else if (state == "indirect-call")
        {
            fixture.Bytes.AsSpan(0x400, 0x30).Fill(0x90);
            Lea(fixture, 0x1000, 8, 0x2320); fixture.Bytes[0x407] = 0xFF; fixture.Bytes[0x408] = 0xD0;
            Lea(fixture, 0x1009, 9, 0x1180); Branch(fixture, 0x1010, 0x8A41A0); fixture.Bytes[0x415] = 0xC3;
        }
        else if (state == "incoming-branch")
        {
            fixture.Bytes.AsSpan(0x400, 0x30).Fill(0x90); fixture.Bytes[0x400] = 0x75; fixture.Bytes[0x401] = 0x0E;
            Lea(fixture, 0x1002, 8, 0x2320); Lea(fixture, 0x1009, 9, 0x1180);
            Branch(fixture, 0x1010, 0x8A41A0); fixture.Bytes[0x415] = 0xC3;
        }
        else
        {
            fixture.Bytes.AsSpan(0x400, 0x30).Fill(0x90);
            Lea(fixture, 0x1000, 8, 0x2320); Lea(fixture, 0x1007, 9, 0x1180);
            byte[] clobber = state switch
            {
                "xchg-second-operand" => [0x49, 0x87, 0xC0], // xchg rax,r8
                "xadd-second-operand" => [0x4C, 0x0F, 0xC1, 0xC8], // xadd rax,r9
                _ => [0x45, 0x33, 0xC0]
            };
            clobber.CopyTo(fixture.Bytes, 0x40E);
            uint call = 0x100E + (uint)clobber.Length;
            Branch(fixture, call, 0x8A41A0); fixture.Bytes[checked((int)call - 0x1000 + 0x405)] = 0xC3;
        }
        Assert.Empty(EnfusionNativeDiscovery.InspectRegistrationMetadata(fixture.Bytes).Bindings);
    }

    [Fact]
    public void ATypeNameWithoutItsConstructorProofRemainsUnresolved()
    {
        using var fixture = Fixture();
        Branch(fixture, 0x1087, 0x1180); // An unrelated function is not the observed type constructor.
        var catalog = EnfusionNativeDiscovery.InspectRegistrationMetadata(fixture.Bytes);
        Assert.Empty(catalog.Types);
        Assert.Null(Assert.Single(catalog.Bindings).DeclaringType);
        Assert.Equal(1, catalog.UnresolvedOwnerCount);
    }

    [Theory]
    [InlineData(0x1ACAD0u, 0x8B6870u, "ChimeraGame")]
    [InlineData(0x2778A0u, 0x277EF0u, "PlayerController")]
    public void SpecializedRegistrationRequiresItsReviewedCallerTargetAndType(uint caller, uint target, string type)
    {
        var updated = EnfusionNativeDiscovery.GetBuild(EnfusionNativeBuild.Module, EnfusionNativeBuild.UpdatedSha256);
        Assert.True(updated.ConstructsType(caller, target, type));
        Assert.False(updated.ConstructsType(caller + 1, target, type));
        Assert.False(updated.ConstructsType(caller, target + 1, type));
        Assert.False(updated.ConstructsType(caller, target, "WrongType"));
        var previous = EnfusionNativeDiscovery.GetBuild(EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256);
        Assert.False(previous.ConstructsType(caller, target, type));
    }

    [Fact]
    public void MalformedFunctionAndSectionBoundsFailClosed()
    {
        using var fixture = Fixture();
        fixture.U32(0xC04, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => EnfusionNativeDiscovery.InspectRegistrationMetadata(fixture.Bytes));
        fixture.U32(0xC04, 0x1030); fixture.U32(fixture.Sections + 16, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => EnfusionNativeDiscovery.InspectRegistrationMetadata(fixture.Bytes));
    }

    [Fact]
    public async Task UnknownExecutableHashesAndCancellationNeverQualifyEvidenceOnlyFixtures()
    {
        using var fixture = Fixture();
        string path = Path.Combine(fixture.Directory, EnfusionNativeBuild.Module);
        await File.WriteAllBytesAsync(path, fixture.Bytes);
        await Assert.ThrowsAsync<NotSupportedException>(() => EnfusionNativeDiscovery.DiscoverAsync(path));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EnfusionNativeDiscovery.DiscoverAsync(path, new CancellationToken(canceled: true)));
        Assert.ThrowsAny<OperationCanceledException>(() => EnfusionNativeDiscovery.InspectRegistrationMetadata(fixture.Bytes, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task GeneratedDllExposesQualifiedReadsAndKeepsTheNativeCatalogUnavailable()
    {
        using var fixture = Fixture();
        var catalog = new EnfusionNativeCatalog("owned fixture", EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256,
            EnfusionNativeDiscovery.ImageSize, [new("IEntity", 0x1925FC0, 0xC83480)],
            [new("IEntity", "GetName", 0x1877CE8, 0x49D770, 0xC83E1B, 0xC83960, "string GetName()"),
             new(null, "UnqualifiedMethod", 0x1900000, 0x100000, 0x100020, 0x100010, null)], ["Owned fixture, no game process."]);
        var plan = EnfusionNativeHelperGenerator.Plan(catalog, "Arma Reforger");
        Assert.Equal(3, plan.PlayerValueCount); Assert.Equal(3, plan.MethodCount);
        var members = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Equal(6, members.Count(member => member.Available));
        Assert.All(members.Where(member => member.Kind == "NativeBinding"), member =>
        { Assert.False(member.Available); Assert.Null(member.HelperName); Assert.Contains("not an arbitrary-call API", member.Reason); });
        Assert.Contains(members, member => member.Member == "UnqualifiedMethod" && member.Signature.Contains("unqualified"));
        var built = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "generated"));
        var assembly = Assembly.Load(File.ReadAllBytes(built.DllPath));
        var api = new FixtureApi();
        var game = (EnfusionGame)Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, api)!;
        Assert.Equal("Owned controlled entity", game.ReadPlayer().Name);
        Assert.Equal(new EnfusionRequest(EnfusionOperation.GetPlayer, EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256), Assert.Single(api.Requests));
        Assert.Null(typeof(EnfusionPlayer).GetProperty("Origin")!.SetMethod);
        Assert.Contains("TrainerStudio.EnfusionNativeEvidence.json", assembly.GetManifestResourceNames());
        Assert.Contains("TryReadPlayer", File.ReadAllText(built.ExamplePath));
        Assert.DoesNotContain("UnqualifiedMethod(", File.ReadAllText(built.SourcePath));
        Assert.Throws<NotSupportedException>(() => EnfusionNativeHelperGenerator.Plan(catalog with { Sha256 = new string('F', 64) }, "wrong build"));
    }

    [Fact]
    public async Task UpdatedHelperBindsTheNewBuildAndSearchesItsOwnCatalogWithoutATarget()
    {
        using var fixture = Fixture();
        var catalog = new EnfusionNativeCatalog("owned fixture", EnfusionNativeBuild.Module, EnfusionNativeBuild.UpdatedSha256,
            EnfusionNativeDiscovery.UpdatedImageSize, [new("IEntity", 0x198EE50, 0xCB24B0)],
            [new(null, "ReadValue", 1, 2, 3, 4, null),
             new("IEntity", "GetName", 1, 0x4A3590, 0xCB2E4B, 0xCB2990, "string GetName()"),
             new("IEntity", "GetOrigin", 1, 0xCF5130, 0xCB2D79, 0xCB2990, "vector GetOrigin()")],
            ["Owned fixture"]);
        var layoutError = Record.Exception(() => EnfusionNativeHelperGenerator.Plan(catalog with { ImageSize = EnfusionNativeDiscovery.ImageSize }, "Arma"));
        Assert.True(layoutError is ArgumentException or NotSupportedException, "Both planners must refuse a different build's image size.");
        var plan = EnfusionNativeHelperGenerator.Plan(catalog, "Arma");
        Assert.Equal(3, plan.PlayerValueCount);
        Assert.Equal(5, plan.MethodCount);
        var members = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Equal(10, members.Count(member => member.Available));
        Assert.Contains(members, member => member.Kind == "NativeType" && member.Type == "IEntity" && !member.Available);
        Assert.Contains(members, member => member.HelperName == "catalog.FindBindings" && member.Available);
        Assert.All(members.Where(member => member.Kind == "NativeBinding"), member => Assert.False(member.Available));
        var built = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "updated"));
        var assembly = Assembly.Load(File.ReadAllBytes(built.DllPath));
        using var evidence = JsonDocument.Parse(assembly.GetManifestResourceStream(EnfusionCatalogGame.ResourceName)!);
        Assert.Equal(EnfusionNativeBuild.UpdatedVersion, evidence.RootElement.GetProperty("version").GetString());
        Assert.Equal(EnfusionNativeBuild.UpdatedSha256, evidence.RootElement.GetProperty("sha256").GetString());

        var offline = (EnfusionCatalogGame)Activator.CreateInstance(assembly.GetType(plan.Prefix + "Catalog")!)!;
        Assert.Equal(1, offline.TypeCount);
        Assert.Equal(3, offline.BindingCount);
        Assert.Equal("IEntity", Assert.Single(offline.FindTypes("entity")).Name);
        Assert.Equal(0xCF5130u, Assert.Single(offline.FindBindings("ientity.GETORIGIN")).WrapperRva);
        Assert.Equal("GetOrigin", Assert.Single(offline.FindBindings("IEntity", offset: 1, count: 1)).Name);
        Assert.Null(Assert.Single(offline.FindBindings("", count: 1)).DeclaringType);
        Assert.Empty(offline.FindBindings("missing"));
        Assert.Empty(offline.FindTypes("", offset: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => offline.FindBindings("", offset: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => offline.FindTypes("", count: 201));

        var api = new FixtureApi();
        var game = (EnfusionGame)Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, api)!;
        Assert.Equal("Owned controlled entity", game.ReadPlayer().Name);
        Assert.Equal(EnfusionNativeBuild.UpdatedSha256, Assert.Single(api.Requests).ExpectedSha256);
    }

    private static NativeBinaryRecoveryTests.NativeFixture Fixture()
    {
        var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        fixture.U32(0x98 + 56, EnfusionNativeDiscovery.ImageSize);
        fixture.Bytes.AsSpan(0x400, 0x200).Fill(0x90);
        Encoding.ASCII.GetBytes("FixtureEntity\0").CopyTo(fixture.Bytes, 0x900);
        Encoding.ASCII.GetBytes("ReadValue\0").CopyTo(fixture.Bytes, 0x920);
        Lea(fixture, 0x1000, 8, 0x2320); Lea(fixture, 0x1007, 9, 0x1180); Branch(fixture, 0x100E, 0x8A41A0); fixture.Bytes[0x413] = 0xC3;
        Lea(fixture, 0x1080, 8, 0x2300); Branch(fixture, 0x1087, 0x892340); Lea(fixture, 0x108C, 8, 0x2300); Branch(fixture, 0x1093, 0x1000, jump: true);
        fixture.Bytes[0x580] = 0xC3;
        fixture.U32(0xC00, 0x1000); fixture.U32(0xC04, 0x1030); fixture.U32(0xC0C, 0x1080); fixture.U32(0xC10, 0x10B0);
        return fixture;
    }
    private static void Lea(NativeBinaryRecoveryTests.NativeFixture fixture, uint site, int register, uint destination)
    {
        int offset = checked((int)site - 0x1000 + 0x400);
        fixture.Bytes[offset] = 0x4C; fixture.Bytes[offset + 1] = 0x8D; fixture.Bytes[offset + 2] = register == 8 ? (byte)0x05 : (byte)0x0D;
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(offset + 3), checked((int)((long)destination - site - 7)));
    }
    private static void Branch(NativeBinaryRecoveryTests.NativeFixture fixture, uint site, uint destination, bool jump = false)
    {
        int offset = checked((int)site - 0x1000 + 0x400); fixture.Bytes[offset] = jump ? (byte)0xE9 : (byte)0xE8;
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(offset + 1), checked((int)((long)destination - site - 5)));
    }
    private sealed class FixtureApi : ITrainerScriptApi
    {
        public readonly List<EnfusionRequest> Requests = [];
        public EnfusionResult Enfusion(EnfusionRequest request)
        { Requests.Add(request); return new() { Ready = true, Confirmed = true, Player = new(7, "Owned controlled entity", new(1, 2, 3)) }; }
        public CancellationToken Cancellation => CancellationToken.None;
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.Delay(milliseconds);
    }
}
