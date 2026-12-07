using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.MakerHost;
using Xunit;

namespace TrainerStudio.MakerHostTests;

public sealed class MethodSignatureDetailsTests
{
    [Fact]
    public void RawHelperIndexKeepsTypesOnlyNamesAndNestedGenerics()
    {
        const string map = "System.Collections.Generic.Dictionary\x60" + "2<System.String,System.Int32>";
        var method = MethodSignatureDetails.FromCSharpSignature($"static {map} Find({map}, System.Byte&, int[,] positions)", "Find");
        Assert.Equal(map, method.ReturnType);
        Assert.Collection(method.Parameters!,
            p => Assert.Equal(new MethodParameterDetail(null, map, null, null, false), p),
            p => Assert.Equal(new(null, "System.Byte", "by reference", null, false), p),
            p => Assert.Equal(new("positions", "int[,]", null, null, false), p));
        var constructor = MethodSignatureDetails.FromCSharpSignature("System.Void .ctor()", ".ctor");
        Assert.Equal("System.Void", constructor.ReturnType);
        Assert.Empty(constructor.Parameters!);
    }

    [Theory]
    [InlineData("bool game.Player.Heal<T>(ref int amount, string reason = \"a,b\")", "Heal")]
    [InlineData("bool ((Game.Player)game.Player).Heal(ref int amount, string reason = \"a,b\")", "Heal")]
    [InlineData("public static bool game.Player.Heal(ref int amount, string reason = \"a,b\")", "game.Player.Heal")]
    public void GeneratedHelperDeclarationIsBoundToTheRequestedCallable(string signature, string name)
    {
        var method = MethodSignatureDetails.FromCSharpSignature(signature, name);
        Assert.Equal("bool", method.ReturnType);
        Assert.Collection(method.Parameters!,
            p => Assert.Equal(new MethodParameterDetail("amount", "int", "ref", null, false), p),
            p => Assert.Equal(new("reason", "string", null, "\"a,b\"", true), p));
        Assert.Null(MethodSignatureDetails.FromCSharpSignature(signature, "OtherMethod").Parameters);
    }

    [Fact]
    public void GodotDefaultsAndUntypedArgumentsPreserveTheirSourceMeaning()
    {
        var method = MethodSignatureDetails.FromGodotSignature("turn(id: int, note = \"x,y\", state = {\"a\": [1, 2]}, unknown) -> bool", "turn");
        Assert.Equal("bool", method.ReturnType);
        Assert.Collection(method.Parameters!,
            p => Assert.Equal(new MethodParameterDetail("id", "int", null, null, false), p),
            p => Assert.Equal(new("note", null, null, "\"x,y\"", true), p),
            p => Assert.Equal(new("state", null, null, "{\"a\": [1, 2]}", true), p),
            p => Assert.Equal(new("unknown", null, null, null, false), p));
        Assert.Null(MethodSignatureDetails.FromGodotSignature("turn()", "turn").ReturnType);
    }

    [Fact]
    public void EveryVerifiedHustleCatalogEntryHasAReadableArgumentList()
    {
        using var stream = typeof(MakerRuntime).Assembly.GetManifestResourceStream("YomiHustle.NetworkMethods.json");
        using var catalog = JsonDocument.Parse(stream ?? throw new InvalidDataException("Missing HUSTLE catalog"));
        foreach (var entry in catalog.RootElement.GetProperty("methods").EnumerateArray())
        {
            string name = entry.GetProperty("name").GetString()!, signature = entry.GetProperty("signature").GetString()!;
            var detail = MethodSignatureDetails.FromGodotSignature(signature, name);
            Assert.True(detail.Parameters != null, signature);
            if (name == "rpc_" && signature.Contains("remotesync"))
                Assert.Equal(new("type", null, null, "\"remotesync\"", true), detail.Parameters![2]);
            if (name == "steam_id_for_match_side") Assert.Equal("int", detail.ReturnType);
        }
    }

    [Fact]
    public void UnknownOrMalformattedSignaturesStayUnknownAndHaveFixedBounds()
    {
        Assert.Null(MethodSignatureDetails.FromCSharpSignature("native named export", "SendRpc").Parameters);
        Assert.Null(MethodSignatureDetails.FromCSharpSignature("bool SendRpc(List<int> value,)", "SendRpc").Parameters);
        Assert.Null(MethodSignatureDetails.FromGodotSignature("turn(id = [1, 2)", "turn").Parameters);
        Assert.Null(MethodSignatureDetails.FromGodotSignature("turn(id = \"missing quote)", "turn").Parameters);
        Assert.Null(MethodSignatureDetails.FromCSharpSignature("int SendRpc(" + string.Join(", ", Enumerable.Repeat("int", 129)) + ")", "SendRpc").Parameters);
        Assert.Null(MethodSignatureDetails.FromCSharpSignature("int SendRpc(" + new string('a', 8192) + ")", "SendRpc").Parameters);
        var raw = new ManagedCatalogMethod("Read", "int", ["int", "string"], false, false, 0, "");
        Assert.All(MethodSignatureDetails.FromManaged(raw).Parameters!, p => Assert.Null(p.Name));
    }
}
