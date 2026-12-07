using System.Globalization;
using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class TrainerHelperGeneratorTests
{
    public static IEnumerable<object[]> NumericKinds()
    {
        yield return [ValueKind.Int8, typeof(sbyte), (sbyte)7, (sbyte)12, (sbyte)5];
        yield return [ValueKind.UInt8, typeof(byte), (byte)7, (byte)12, (byte)5];
        yield return [ValueKind.Int16, typeof(short), (short)7, (short)12, (short)5];
        yield return [ValueKind.UInt16, typeof(ushort), (ushort)7, (ushort)12, (ushort)5];
        yield return [ValueKind.Int32, typeof(int), 7, 12, 5];
        yield return [ValueKind.UInt32, typeof(uint), 7u, 12u, 5u];
        yield return [ValueKind.Int64, typeof(long), 7L, 12L, 5L];
        yield return [ValueKind.UInt64, typeof(ulong), 7UL, 12UL, 5UL];
        yield return [ValueKind.Float32, typeof(float), 7f, 12f, 5f];
        yield return [ValueKind.Float64, typeof(double), 7d, 12d, 5d];
    }

    [Theory]
    [MemberData(nameof(NumericKinds))]
    public void GeneratedHelpersExposeAndOperateOnTheExactNumericType(ValueKind kind, Type type, object start, object expected, object delta)
    {
        var definition = Definition(kind);
        var api = new FakeApi();
        api.Values[0x1000] = start;
        object helper = CreateHelper(definition, api);
        Assert.Equal(type, helper.GetType().GetMethod("ReadAmmo")!.ReturnType);
        Assert.Equal(start, Invoke(helper, "ReadAmmo"));
        Assert.Equal(expected, Invoke(helper, "AddAmmo", delta));
        Assert.Equal(expected, api.Values[0x1000]);
        Assert.Equal(start, Invoke(helper, "SetAmmo", start));
        Assert.Equal(start, api.Values[0x1000]);
        Assert.NotEmpty(api.Observations);
        Assert.NotEmpty(api.Logs);
        Assert.Equal(3, api.Resolutions.Count);
    }

    [Theory]
    [MemberData(nameof(NumericKinds))]
    public void GenericMethodsWorkWithoutNamedFieldsAndResolveEachOperation(ValueKind kind, Type type, object start, object expected, object delta)
    {
        var api = new FakeApi { NextAddress = number => 0x1000UL + (ulong)number * 0x100UL };
        api.Values[0x1100] = start;
        api.Values[0x1200] = delta;
        object helper = CreateHelper(EmptyDefinition(), api);
        var recipe = Definition(kind).Fields[0].Recipe;

        Assert.Equal(start, InvokeGeneric(helper, "Read", type, recipe));
        Assert.Equal(expected, InvokeGeneric(helper, "Set", type, recipe, expected));
        Assert.Equal(2, api.Resolutions.Count);
        Assert.Equal(new ulong[] { 0x1100, 0x1200, 0x1200 }, api.Reads);
        Assert.Equal(0x1200UL, Assert.Single(api.Writes).Address);
        Assert.Equal(expected, api.Values[0x1200]);
        Assert.Equal(2, api.Logs.Count);
        Assert.Empty(api.Observations);
    }

    [Fact]
    public void EmptyHelpersCompileAndInspectOnlyReportsReadiness()
    {
        var definition = EmptyDefinition();
        var api = new FakeApi();
        object helper = CreateHelper(definition, api);
        Invoke(helper, "InspectAll");

        Assert.Contains("Helper ready", Assert.Single(api.Logs));
        Assert.Empty(api.Resolutions);
        Assert.Empty(api.Reads);
        Assert.Empty(api.Writes);
        Assert.Empty(api.Observations);
        AssertScriptCompiles(TrainerHelperGenerator.GenerateScript(definition));
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.GenerateScript(definition, TrainerHelperAction.Set));
    }

    [Theory]
    [InlineData(typeof(bool))]
    [InlineData(typeof(decimal))]
    [InlineData(typeof(DateTime))]
    public void GenericMethodsRejectUnsupportedStructsBeforeAccessingMemory(Type type)
    {
        var api = new FakeApi();
        object helper = CreateHelper(EmptyDefinition(), api);
        var recipe = Definition().Fields[0].Recipe;
        Assert.Throws<NotSupportedException>(() => InvokeGeneric(helper, "Read", type, recipe));
        Assert.Throws<NotSupportedException>(() => InvokeGeneric(helper, "Set", type, recipe, Activator.CreateInstance(type)!));
        Assert.Empty(api.Resolutions);
        Assert.Empty(api.Reads);
        Assert.Empty(api.Writes);
    }

    [Theory]
    [InlineData(ValueKind.Float32)]
    [InlineData(ValueKind.Float64)]
    public void GenericMethodsRejectNonFiniteInputsAndExistingValues(ValueKind kind)
    {
        Type type = kind == ValueKind.Float32 ? typeof(float) : typeof(double);
        object valid = kind == ValueKind.Float32 ? (object)5f : 5d;
        object invalid = kind == ValueKind.Float32 ? (object)float.NaN : double.PositiveInfinity;
        var api = new FakeApi();
        object helper = CreateHelper(EmptyDefinition(), api);
        var recipe = Definition(kind).Fields[0].Recipe;

        Assert.Throws<ArgumentOutOfRangeException>(() => InvokeGeneric(helper, "Set", type, recipe, invalid));
        Assert.Empty(api.Resolutions);
        api.Values[0x1000] = invalid;
        Assert.Throws<ArgumentOutOfRangeException>(() => InvokeGeneric(helper, "Read", type, recipe));
        Assert.Throws<ArgumentOutOfRangeException>(() => InvokeGeneric(helper, "Set", type, recipe, valid));
        Assert.Empty(api.Writes);
        Assert.Empty(api.Logs);
        Assert.Empty(api.Observations);
    }

    [Fact]
    public void GenericMethodsRejectInvalidOrSessionOnlyRecipesBeforeResolving()
    {
        var api = new FakeApi();
        object helper = CreateHelper(EmptyDefinition(), api);
        AddressRecipe[] recipes =
        [
            new() { Kind = AddressKind.Absolute, Address = 0x1000, SessionId = Guid.NewGuid() },
            new() { Kind = (AddressKind)999, Module = "Game.exe" },
            new() { Kind = AddressKind.ModuleOffset, Module = "" },
            new() { Kind = AddressKind.ModuleOffset, Module = "Game.exe", Offset = -1 },
            new() { Kind = AddressKind.PointerChain, Module = "Game.exe", PointerOffsets = [] },
            new() { Kind = AddressKind.PointerChain, Module = "Game.exe", PointerOffsets = Enumerable.Repeat(8L, 33).ToList() },
            new() { Kind = AddressKind.Pattern, Module = "Game.exe", Pattern = "?? ??" },
            new() { Kind = AddressKind.Pattern, Module = "Game.exe", Pattern = "GG 01" }
        ];
        foreach (var recipe in recipes)
        {
            Assert.ThrowsAny<ArgumentException>(() => InvokeGeneric(helper, "Read", typeof(int), recipe));
            Assert.ThrowsAny<ArgumentException>(() => InvokeGeneric(helper, "Set", typeof(int), recipe, 10));
        }
        Assert.Empty(api.Resolutions);
        Assert.Empty(api.Reads);
        Assert.Empty(api.Writes);
    }

    [Theory]
    [InlineData(AddressKind.PointerChain)]
    [InlineData(AddressKind.Pattern)]
    public void GenericMethodsPassAnIndependentPersistentRecipeToTheBroker(AddressKind kind)
    {
        var recipe = new AddressRecipe { Kind = kind, Module = "Game.dll", Offset = 64, Pattern = "4D 5A ??", PointerOffsets = [16, 8], Address = 0xDEAD, SessionId = Guid.NewGuid() };
        var api = new FakeApi();
        api.Values[0x1000] = 12;
        object helper = CreateHelper(EmptyDefinition(), api);
        Assert.Equal(12, InvokeGeneric(helper, "Read", typeof(int), recipe));
        var resolved = Assert.Single(api.Resolutions);
        Assert.Equal(kind, resolved.Kind);
        Assert.Equal(recipe.Module, resolved.Module);
        Assert.Equal(recipe.Offset, resolved.Offset);
        Assert.Equal(recipe.Pattern, resolved.Pattern);
        Assert.Equal(recipe.PointerOffsets, resolved.PointerOffsets);
        Assert.NotSame(recipe.PointerOffsets, resolved.PointerOffsets);
        Assert.NotSame(recipe, resolved);
        Assert.Null(resolved.SessionId);
        Assert.Equal(0UL, resolved.Address);
        Assert.NotNull(recipe.SessionId);
        Assert.Equal(0xDEADUL, recipe.Address);
    }

    [Fact]
    public void GenericSetDoesNotReportSuccessAfterResolutionReadOrReadBackFailure()
    {
        var recipe = Definition().Fields[0].Recipe;
        var api = new FakeApi { NextAddress = _ => throw new IOException("Target unavailable") };
        object helper = CreateHelper(EmptyDefinition(), api);
        Assert.Throws<IOException>(() => InvokeGeneric(helper, "Set", typeof(int), recipe, 30));
        Assert.Empty(api.Reads);
        Assert.Empty(api.Writes);

        api.NextAddress = null;
        Assert.Throws<KeyNotFoundException>(() => InvokeGeneric(helper, "Set", typeof(int), recipe, 30));
        Assert.Empty(api.Writes);

        api.Values[0x1000] = 4;
        api.IgnoreWrites = true;
        Assert.Throws<InvalidOperationException>(() => InvokeGeneric(helper, "Set", typeof(int), recipe, 30));
        Assert.Equal(4, api.Values[0x1000]);
        Assert.Single(api.Writes);
        Assert.Empty(api.Logs);
        Assert.Empty(api.Observations);
    }

    [Fact]
    public void GenericOperationsHonorCancellationBeforeResolutionAndBeforeWriting()
    {
        var recipe = Definition().Fields[0].Recipe;
        var api = new FakeApi { Cancellation = new CancellationToken(true) };
        object helper = CreateHelper(EmptyDefinition(), api);
        Assert.ThrowsAny<OperationCanceledException>(() => InvokeGeneric(helper, "Read", typeof(int), recipe));
        Assert.ThrowsAny<OperationCanceledException>(() => InvokeGeneric(helper, "Set", typeof(int), recipe, 30));
        Assert.Empty(api.Resolutions);

        using var cancellation = new CancellationTokenSource();
        api.Cancellation = cancellation.Token;
        api.Values[0x1000] = 4;
        api.AfterRead = _ => cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => InvokeGeneric(helper, "Set", typeof(int), recipe, 30));
        Assert.Single(api.Reads);
        Assert.Empty(api.Writes);
        Assert.Empty(api.Logs);
        Assert.Empty(api.Observations);
    }

    [Theory]
    [InlineData(TrainerHelperAction.InspectAll)]
    [InlineData(TrainerHelperAction.Read)]
    [InlineData(TrainerHelperAction.Set)]
    [InlineData(TrainerHelperAction.Add)]
    [InlineData(TrainerHelperAction.Toggle)]
    [InlineData(TrainerHelperAction.Freeze)]
    public void EveryGeneratedActionCompilesAsASelfContainedScript(TrainerHelperAction action)
    {
        var definition = Definition();
        string script = TrainerHelperGenerator.GenerateScript(definition, action, definition.Fields[0].Id, "10", "0", 100);
        Assert.DoesNotContain("#r ", script);
        Assert.DoesNotContain("#load ", script);
        AssertScriptCompiles(script);
    }

    [Fact]
    public async Task EmbeddedHelperMethodsAppearInTheExistingAutocompleteService()
    {
        var definition = Definition();
        string prefix = "var trainer = new MyTrainer(Api);\ntrainer.";
        string code = prefix + ";\n" + TrainerHelperGenerator.GenerateSource(definition);
        using var service = new ScriptCompletionService();
        var result = await service.GetCompletionsAsync(code, prefix.Length);
        Assert.NotNull(result);
        Assert.Contains(result.Items, item => item.Text == "ReadAmmo");
        var set = Assert.Single(result.Items, item => item.Text == "SetAmmo");
        Assert.Contains("int value", set.Description);
        Assert.Contains(result.Items, item => item.Text == "AddAmmo");
        Assert.Contains(result.Items, item => item.Text == "FreezeAmmo");
    }

    [Fact]
    public void OperationsResolveAgainButWriteAndReadBackUseTheSameAddress()
    {
        var api = new FakeApi { NextAddress = number => 0x1000UL + (ulong)number * 0x100UL };
        // A different simulated object is reached by each operation.
        api.Values[0x1100] = 4;
        api.Values[0x1200] = 8;
        api.Values[0x1300] = 10;
        object helper = CreateHelper(Definition(), api);
        Assert.Equal(4, Invoke(helper, "ReadAmmo"));
        Assert.Equal(30, Invoke(helper, "SetAmmo", 30));
        Assert.Equal(15, Invoke(helper, "AddAmmo", 5));
        Assert.Equal(3, api.Resolutions.Count);
        Assert.Equal(new ulong[] { 0x1200, 0x1300 }, api.Writes.Select(x => x.Address));
        Assert.Equal(30, api.Values[0x1200]);
        Assert.Equal(15, api.Values[0x1300]);
    }

    [Fact]
    public void FailedWriteReadBackDoesNotReportASuccessfulValue()
    {
        var api = new FakeApi { IgnoreWrites = true };
        api.Values[0x1000] = 4;
        object helper = CreateHelper(Definition(), api);
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "SetAmmo", 30));
        Assert.Equal(4, api.Values[0x1000]);
        Assert.Empty(api.Observations);
    }

    [Fact]
    public void ValuesOutsideConfiguredBoundsAreRejectedBeforeWriting()
    {
        var definition = Definition();
        definition.Fields[0].Minimum = "0";
        definition.Fields[0].Maximum = "100";
        var api = new FakeApi();
        api.Values[0x1000] = 95;
        object helper = CreateHelper(definition, api);
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "SetAmmo", -1));
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "SetAmmo", 101));
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "AddAmmo", 10));
        Assert.Empty(api.Writes);
    }

    [Fact]
    public void IntegerOverflowIsRejectedBeforeWriting()
    {
        var api = new FakeApi();
        api.Values[0x1000] = int.MaxValue;
        object helper = CreateHelper(Definition(), api);
        Assert.Throws<OverflowException>(() => Invoke(helper, "AddAmmo", 1));
        Assert.Empty(api.Writes);
    }

    [Theory]
    [InlineData(ValueKind.Float32)]
    [InlineData(ValueKind.Float64)]
    public void NonFiniteFloatingPointValuesAreRejected(ValueKind kind)
    {
        var api = new FakeApi();
        api.Values[0x1000] = kind == ValueKind.Float32 ? (object)1f : 1d;
        object helper = CreateHelper(Definition(kind), api);
        object infinity = kind == ValueKind.Float32 ? (object)float.PositiveInfinity : double.PositiveInfinity;
        object nan = kind == ValueKind.Float32 ? (object)float.NaN : double.NaN;
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "SetAmmo", infinity));
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "SetAmmo", nan));
        Assert.Empty(api.Writes);
    }

    [Fact]
    public void ToggleChecksItsCurrentStateAndCanSwitchBothDirections()
    {
        var api = new FakeApi();
        api.Values[0x1000] = 0;
        object helper = CreateHelper(Definition(), api);
        Assert.Equal(1, Invoke(helper, "ToggleAmmo", 0, 1));
        Assert.Equal(0, Invoke(helper, "ToggleAmmo", 0, 1));
        api.Values[0x1000] = 99;
        int writes = api.Writes.Count;
        Assert.ThrowsAny<Exception>(() => Invoke(helper, "ToggleAmmo", 0, 1));
        Assert.Equal(writes, api.Writes.Count);
    }

    [Fact]
    public async Task FreezeObservesCancellationAndDoesNotWriteAgainAfterStopping()
    {
        using var cancellation = new CancellationTokenSource();
        var api = new FakeApi { Cancellation = cancellation.Token, OnDelay = _ => { cancellation.Cancel(); return Task.FromCanceled(cancellation.Token); } };
        api.Values[0x1000] = 5;
        object helper = CreateHelper(Definition(), api);
        var task = (Task)Invoke(helper, "FreezeAmmo", 30, 100)!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Single(api.Writes);
        Assert.Equal(30, api.Values[0x1000]);
    }

    [Fact]
    public void AlreadyCancelledOperationsDoNotResolveOrWrite()
    {
        var api = new FakeApi { Cancellation = new CancellationToken(true) };
        object helper = CreateHelper(Definition(), api);
        Assert.ThrowsAny<OperationCanceledException>(() => Invoke(helper, "SetAmmo", 30));
        Assert.Empty(api.Resolutions);
        Assert.Empty(api.Writes);
    }

    [Theory]
    [InlineData("Ammo; System.IO.File.Delete(\"x\")")]
    [InlineData("Ammo\n{}")]
    [InlineData("class")]
    [InlineData("1Ammo")]
    [InlineData("")]
    public void InvalidFieldIdentifiersAreRejected(string name)
    {
        var definition = Definition();
        definition.Fields[0].Name = name;
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.GenerateSource(definition));
    }

    [Fact]
    public void DuplicateFieldsAndGeneratedMemberNameCollisionsAreRejected()
    {
        var definition = Definition();
        definition.Fields.Add(definition.Fields[0] with { Id = Guid.NewGuid() });
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.Validate(definition));
        definition = Definition();
        definition.ClassName = "ReadAmmo";
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.Validate(definition));
    }

    [Theory]
    [InlineData("InspectAll")]
    [InlineData("_api")]
    [InlineData("System")]
    [InlineData("TrainerStudio")]
    [InlineData("Api")]
    [InlineData("Cancellation")]
    [InlineData("CON")]
    [InlineData("COM1")]
    [InlineData("lpt9")]
    [InlineData("Read")]
    [InlineData("Set")]
    [InlineData("CheckRecipe")]
    [InlineData("CheckValue")]
    [InlineData("LogGeneric")]
    public void ClassNamesCannotCollideWithTheFixedGeneratedMembers(string name)
    {
        var definition = Definition();
        definition.ClassName = name;
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.Validate(definition));
    }

    [Fact]
    public void AbsoluteAddressesCannotBecomeReusableHelpers()
    {
        var definition = Definition();
        definition.Fields[0].Recipe = new AddressRecipe { Kind = AddressKind.Absolute, Address = 0x1000, SessionId = Guid.NewGuid() };
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.GenerateSource(definition));
    }

    [Theory]
    [InlineData("101", "100")]
    [InlineData("not-a-number", "100")]
    [InlineData("0", "2147483648")]
    public void InvalidBoundsAreRejectedAtGeneration(string minimum, string maximum)
    {
        var definition = Definition();
        definition.Fields[0].Minimum = minimum;
        definition.Fields[0].Maximum = maximum;
        Assert.ThrowsAny<Exception>(() => TrainerHelperGenerator.GenerateSource(definition));
    }

    [Fact]
    public void RecipeStringsAreDataAndCannotEscapeIntoGeneratedCode()
    {
        var definition = Definition();
        string module = "A\"; throw new Exception(\"injected\"); //\\module.dll";
        definition.Fields[0].Recipe.Module = module;
        var api = new FakeApi();
        api.Values[0x1000] = 12;
        object helper = CreateHelper(definition, api);
        Assert.Equal(12, Invoke(helper, "ReadAmmo"));
        Assert.Equal(module, Assert.Single(api.Resolutions).Module);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportCreatesIndependentImmutableDllSourceAndCompileableExample(bool withoutNamedFields)
    {
        string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.HelperExport." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var definition = withoutNamedFields ? EmptyDefinition() : Definition();
            var first = await TrainerHelperGenerator.BuildDllAsync(definition, folder);
            byte[] original = await File.ReadAllBytesAsync(first.DllPath);
            Assert.Equal(TrainerHelperGenerator.GenerateSource(definition), await File.ReadAllTextAsync(first.ReferenceSourcePath ?? first.SourcePath));
            HelperSymbols.AssertMatches(first.DllPath, first.PdbPath, new Dictionary<string, string> { [Path.GetFileName(first.SourcePath)] = await File.ReadAllTextAsync(first.SourcePath) });
            Assert.True(File.Exists(first.XmlPath));
            AssertScriptCompiles(await File.ReadAllTextAsync(first.ExamplePath));
            var exportedType = Assembly.Load(original).GetType(definition.ClassName)!;
            Assert.True(exportedType.GetMethod("Read")!.IsGenericMethodDefinition);
            Assert.True(exportedType.GetMethod("Set")!.IsGenericMethodDefinition);
            var second = await TrainerHelperGenerator.BuildDllAsync(definition, folder);
            HelperSymbols.AssertMatches(second.DllPath, second.PdbPath, new Dictionary<string, string> { [Path.GetFileName(second.SourcePath)] = await File.ReadAllTextAsync(second.SourcePath) });
            Assert.NotEqual(first.Directory, second.Directory);
            Assert.Equal(original, await File.ReadAllBytesAsync(first.DllPath));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TrainerHelperGenerator.BuildDllAsync(definition, folder, cancellation.Token));
        }
        finally { DeleteTestFolder(folder); }
    }

    [Fact]
    public void GeneratedPatternPointerHelperPreservesItsRelativeRootAndResolvesEveryAction()
    {
        var definition = Definition();
        definition.Fields[0].Recipe = new()
        {
            Kind = AddressKind.PatternPointerChain, Module = "game.dll", Pattern = "AB CD ?? ?? ?? ?? EF",
            PatternOffset = 2, PatternRelative32 = true, PointerOffsets = [16, 32]
        };
        var api = new FakeApi(); api.Values[0x1000] = 10;
        object helper = CreateHelper(definition, api);
        Assert.Equal(10, Invoke(helper, "ReadAmmo"));
        Assert.Equal(20, Invoke(helper, "SetAmmo", 20));
        Assert.Equal(2, api.Resolutions.Count);
        Assert.All(api.Resolutions, recipe =>
        {
            Assert.Equal(AddressKind.PatternPointerChain, recipe.Kind);
            Assert.True(recipe.PatternRelative32);
            Assert.Equal(2, recipe.PatternOffset);
            Assert.Equal(new long[] { 16, 32 }, recipe.PointerOffsets);
        });
        AssertScriptCompiles(TrainerHelperGenerator.GenerateScript(definition));
    }

    [Fact]
    public void ManagedBooleanHelperUsesOneAtomicBrokerOperationAndCompilesForSharing()
    {
        var definition = ManagedDefinition(boolean: true);
        var api = new FakeApi { OnManaged = request => new(request.Value, "false", ValueKind.UInt8, true, "Game.State.Enabled", Guid.NewGuid()) };
        object helper = CreateHelper(definition, api);
        Assert.Equal(true, Invoke(helper, "SetAmmo", true));
        var request = Assert.Single(api.ManagedRequests);
        Assert.Equal(ManagedFieldOperation.Set, request.Operation);
        Assert.Equal("True", request.Value);
        Assert.Empty(api.Writes); Assert.Empty(api.Reads); Assert.Empty(api.Resolutions);
        Assert.Null(helper.GetType().GetMethod("AddAmmo"));
        Assert.Null(helper.GetType().GetMethod("FreezeAmmo"));
        var control = TrainerHelperGenerator.GenerateControl(definition, TrainerHelperAction.Set, definition.Fields[0].Id, "true");
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        AssertScriptCompiles(control.Script);
        Assert.Throws<ArgumentException>(() => TrainerHelperGenerator.GenerateScript(definition, TrainerHelperAction.Freeze, definition.Fields[0].Id, "true"));
        Assert.Throws<ArgumentException>(() => TrainerHelperGenerator.GenerateScript(definition, TrainerHelperAction.Add, definition.Fields[0].Id, "1"));
    }

    [Fact]
    public void ManagedNumericAdditionAndReadonlyFieldsKeepTheirRuntimeSemantics()
    {
        var definition = ManagedDefinition(boolean: false);
        definition.Fields[0].Minimum = "0"; definition.Fields[0].Maximum = "100";
        var api = new FakeApi { OnManaged = request => new("30", "20", ValueKind.Int32, false, "Game.State.Amount", Guid.NewGuid()) };
        object helper = CreateHelper(definition, api);
        Assert.Equal(30, Invoke(helper, "AddAmmo", 10));
        Assert.Equal(ManagedFieldOperation.Add, Assert.Single(api.ManagedRequests).Operation);
        Assert.Equal("100", api.ManagedRequests[0].Maximum);
        Assert.Empty(api.Writes); Assert.Empty(api.Reads); Assert.Empty(api.Resolutions);
        definition.Fields[0].Managed!.IsReadOnly = true;
        var readOnly = CreateHelper(definition, api);
        Assert.Null(readOnly.GetType().GetMethod("SetAmmo"));
        AssertScriptCompiles(TrainerHelperGenerator.GenerateScript(definition, TrainerHelperAction.Read, definition.Fields[0].Id));
        Assert.Throws<InvalidOperationException>(() => TrainerHelperGenerator.GenerateControl(definition, TrainerHelperAction.Set, definition.Fields[0].Id, "10"));
    }

    private static TrainerHelperDefinition ManagedDefinition(bool boolean) => new()
    {
        ClassName = "ManagedFixtureHelper", Fields = [new() { Name = "Ammo", ValueKind = boolean ? ValueKind.UInt8 : ValueKind.Int32,
            Managed = new() { Module = "Game.dll", TypeName = "Game.State", StaticField = boolean ? "Enabled" : "Amount",
                StaticFieldType = boolean ? "System.Boolean" : "System.Int32", ValueKind = boolean ? ValueKind.UInt8 : ValueKind.Int32, IsBoolean = boolean } }]
    };

    private static TrainerHelperDefinition Definition(ValueKind kind = ValueKind.Int32) => new()
    {
        ClassName = "MyTrainer",
        Fields = [new TrainerHelperField
        {
            Name = "Ammo", ValueKind = kind,
            Recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.exe", Offset = 128 }
        }]
    };

    private static TrainerHelperDefinition EmptyDefinition() => new() { ClassName = "MyTrainer", Fields = [] };

    private static object CreateHelper(TrainerHelperDefinition definition, FakeApi api)
    {
        if (RustHelperEmitter.Enabled)
        {
            string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.RustRecipeTest." + Guid.NewGuid().ToString("N"));
            try
            {
                var build = TrainerHelperGenerator.BuildDllAsync(definition, folder).GetAwaiter().GetResult();
                var emitted = Assembly.Load(File.ReadAllBytes(build.DllPath));
                Assert.Contains("TrainerStudio.RustHelper.json", emitted.GetManifestResourceNames());
                Type facade = Assert.Single(emitted.GetExportedTypes(), x => x.Name == definition.ClassName);
                return Activator.CreateInstance(facade, api)!;
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        }
        string source = TrainerHelperGenerator.GenerateSource(definition);
        var compilation = CSharpCompilation.Create("HelperTest." + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source)], References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        var assembly = Assembly.Load(output.ToArray());
        Type type = Assert.Single(assembly.GetExportedTypes(), x => x.Name == definition.ClassName);
        return Activator.CreateInstance(type, api)!;
    }

    private static IEnumerable<MetadataReference> References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(ITrainerScriptApi).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));

    private static void AssertScriptCompiles(string source)
    {
        var options = ScriptOptions.Default.AddReferences(typeof(ITrainerScriptApi).Assembly, typeof(FakeApi).Assembly)
            .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
        var diagnostics = CSharpScript.Create(source, options, typeof(FakeApi)).Compile()
            .Where(x => x.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(diagnostics.Length == 0, string.Join(Environment.NewLine, diagnostics.Select(x => x.ToString())));
    }

    private static object? Invoke(object helper, string name, params object[] arguments)
    {
        try { return helper.GetType().GetMethod(name)!.Invoke(helper, arguments); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static object? InvokeGeneric(object helper, string name, Type type, params object[] arguments)
    {
        try { return helper.GetType().GetMethod(name)!.MakeGenericMethod(type).Invoke(helper, arguments); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static void DeleteTestFolder(string folder)
    {
        // Test-owned absolute path, generated under the temp directory above.
        string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.HelperExport."));
        if (!Path.GetFullPath(folder).StartsWith(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
        Directory.Delete(folder, recursive: true);
    }

    public sealed class FakeApi : ITrainerScriptApi
    {
        public ITrainerScriptApi Api => this;
        public CancellationToken Cancellation { get; set; }
        public Dictionary<ulong, object> Values { get; } = [];
        public List<AddressRecipe> Resolutions { get; } = [];
        public List<ManagedFieldRequest> ManagedRequests { get; } = [];
        public Func<ManagedFieldRequest, ManagedFieldValue>? OnManaged { get; set; }
        public ManagedFieldValue Managed(ManagedFieldRequest request)
        {
            ManagedRequests.Add(request);
            return OnManaged?.Invoke(request) ?? throw new NotSupportedException();
        }
        public List<ulong> Reads { get; } = [];
        public List<(ulong Address, object Value)> Writes { get; } = [];
        public List<string> Logs { get; } = [];
        public List<(string Key, string Label, string Value, string? Subject)> Observations { get; } = [];
        public Func<int, ulong>? NextAddress { get; set; }
        public Func<int, Task>? OnDelay { get; set; }
        public Action<ulong>? AfterRead { get; set; }
        public bool IgnoreWrites { get; set; }
        public ulong Resolve(AddressRecipe recipe)
        {
            Cancellation.ThrowIfCancellationRequested();
            Resolutions.Add(recipe);
            return NextAddress?.Invoke(Resolutions.Count) ?? 0x1000;
        }
        public T Read<T>(ulong address) where T : struct
        {
            Reads.Add(address);
            T value = (T)Values[address];
            AfterRead?.Invoke(address);
            return value;
        }
        public void Write<T>(ulong address, T value) where T : struct
        {
            Cancellation.ThrowIfCancellationRequested();
            Writes.Add((address, value));
            if (!IgnoreWrites) Values[address] = value;
        }
        public void Log(object? value) => Logs.Add(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        public void ReportState(string key, string label, string value, string? subject = null)
        {
            // Match the real worker's reporting contract, including generated keys.
            Assert.InRange(key.Length, 1, 64);
            Assert.InRange(label.Length, 1, 128);
            Assert.InRange(value.Length, 1, 256);
            Assert.True(subject is null || subject.Length <= 256);
            Observations.Add((key, label, value, subject));
        }
        public Task Delay(int milliseconds) => OnDelay?.Invoke(milliseconds) ?? Task.Delay(milliseconds, Cancellation);
    }
}
