using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class TrainerCompatibilityTests
{
    [Fact]
    public void GeneratedScriptEligibilityIsBoundToSourceAndFieldSnapshot()
    {
        var field = Field();
        var control = new TrainerControl { Kind = ControlKind.Script, Script = "Log(\"fixture\");" };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.NotNull(control.UpdateCompatibility);
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        field.Recipe.PatternOffset = 0;
        Assert.True(TrainerCompatibility.CanRevalidate(control)); // Authoring field was cloned.
        Assert.False(TrainerCompatibility.CanRevalidate(control with { Script = control.Script + "\nWrite(1UL, 1);" }));
        control.UpdateCompatibility!.Fields[0].Recipe.Pattern = "AA AA AA AA AA AA AA AA AA AA AA AA AA AA AA AA ?? ?? ?? ??";
        Assert.False(TrainerCompatibility.CanRevalidate(control));
        TrainerCompatibility.ValidateManifest(control.UpdateCompatibility); // Stale manifests remain editable.
    }

    [Fact]
    public void NumericEligibilityRequiresExactDeclaredRecipeAndType()
    {
        var field = Field();
        var control = new TrainerControl { Kind = ControlKind.Button, Recipe = field.Recipe, ValueKind = field.ValueKind };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { ValueKind = ValueKind.Float32 }));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { Recipe = field.Recipe with { PatternOffset = 15 } }));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { Recipe = field.Recipe with { Pattern = field.Recipe.Pattern.Replace("10", "FF") } }));
    }

    [Fact]
    public void WeakAbsoluteMachineSpecificAndUnanchoredRecipesDoNotBecomeEligible()
    {
        var field = Field();
        AddressRecipe[] unsuitable =
        [
            new() { Kind = AddressKind.ModuleOffset, Module = "game.exe", Offset = 100 },
            new() { Kind = AddressKind.Absolute, Address = 100 },
            field.Recipe with { Module = @"C:\Game\game.exe" },
            field.Recipe with { Pattern = "AA BB CC DD ?? ?? ?? ??", PatternOffset = 4 },
            field.Recipe with { PatternOffset = 1_000_000 },
            field.Recipe with { PatternOffset = -1 },
            field.Recipe with { PatternOffset = 0 },
            field.Recipe with { PatternRelative32 = true },
        ];
        foreach (var recipe in unsuitable)
        {
            var control = new TrainerControl { Recipe = recipe };
            Assert.Null(TrainerCompatibility.Create(control, [field with { Recipe = recipe }]));
        }
    }

    [Fact]
    public void RelativeDisplacementAndPointerRootsMustBeInsideWildcardSpan()
    {
        var field = Field();
        field.Recipe.Kind = AddressKind.PatternPointerChain;
        field.Recipe.PatternRelative32 = true;
        Assert.True(TrainerCompatibility.IsSignatureField(field));
        field.Recipe.PatternRelative32 = false;
        field.Recipe.PointerOffsets = [0];
        Assert.False(TrainerCompatibility.IsSignatureField(field)); // Eight pointer bytes required.
        field.Recipe.Pattern += " ?? ?? ?? ??";
        Assert.True(TrainerCompatibility.IsSignatureField(field));
        field.Recipe.PointerOffsets = [];
        Assert.False(TrainerCompatibility.IsSignatureField(field));
    }

    [Theory]
    [InlineData(ValueKind.Float32, "NaN")]
    [InlineData(ValueKind.Float64, "Infinity")]
    [InlineData(ValueKind.Int8, "128")]
    [InlineData(ValueKind.UInt64, "18446744073709551616")]
    [InlineData(ValueKind.UInt32, "-1")]
    public void RevalidationRejectsValuesOutsideNumericType(ValueKind kind, string value)
    {
        var field = Field() with { ValueKind = kind };
        Assert.Throws<InvalidOperationException>(() => TrainerCompatibility.ValidateObservation(field, value));
    }

    [Fact]
    public void RevalidationPreservesUInt64PrecisionAndAppliesConfiguredBounds()
    {
        var field = Field() with { ValueKind = ValueKind.UInt64, Minimum = "18446744073709551614", Maximum = "18446744073709551615" };
        TrainerCompatibility.ValidateObservation(field, "18446744073709551615");
        Assert.Throws<InvalidOperationException>(() => TrainerCompatibility.ValidateObservation(field, "18446744073709551613"));
    }

    [Fact]
    public async Task AllDeclaredValuesAreCheckedWithoutWrites()
    {
        var first = Field();
        var second = Field() with { Id = Guid.NewGuid(), Name = "Second", Minimum = "0", Maximum = "100" };
        var control = new TrainerControl { Kind = ControlKind.Script };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [first, second]);
        var session = new FakeSession();
        await TrainerCompatibilityChecks.RevalidateAsync(control, session);
        Assert.Equal(2, session.Resolves);
        Assert.Equal(2, session.Reads);
        Assert.Equal(0, session.Writes);
    }

    [Fact]
    public async Task MissingSignatureBoundsFailureAndChangedSessionStopPreflight()
    {
        var field = Field() with { Minimum = "0", Maximum = "100" };
        var control = new TrainerControl { Kind = ControlKind.Script };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        var missing = new FakeSession { ResolveError = "The byte pattern matches multiple locations." };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TrainerCompatibilityChecks.RevalidateAsync(control, missing));
        Assert.Contains("multiple locations", error.Message);
        Assert.Equal(0, missing.Reads);
        var bounds = new FakeSession { Value = "101" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => TrainerCompatibilityChecks.RevalidateAsync(control, bounds));
        var replaced = new FakeSession { ChangeAfterResolve = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => TrainerCompatibilityChecks.RevalidateAsync(control, replaced));
        Assert.Equal(0, replaced.Reads);
        Assert.Equal(0, missing.Writes + bounds.Writes + replaced.Writes);
    }

    [Fact]
    public async Task CancellationDoesNotResolveOrRead()
    {
        var control = new TrainerControl { Kind = ControlKind.Script };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [Field()]);
        var session = new FakeSession();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TrainerCompatibilityChecks.RevalidateAsync(control, session, new CancellationToken(true)));
        Assert.Equal(0, session.Resolves + session.Reads + session.Writes);
    }

    [Fact]
    public async Task NumericRequestedValuesMustRespectManifestBoundsBeforeAnyRead()
    {
        var field = Field() with { Minimum = "0", Maximum = "99" };
        var control = new TrainerControl { Kind = ControlKind.Slider, Recipe = field.Recipe, Value = "100" };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        var session = new FakeSession();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TrainerCompatibilityChecks.RevalidateAsync(control, session));
        Assert.Contains("requested value", error.Message);
        Assert.Equal(0, session.Resolves + session.Reads + session.Writes);
        await TrainerCompatibilityChecks.RevalidateAsync(control with { Value = "99" }, session);
        Assert.Equal(1, session.Reads);
    }

    private static TrainerHelperField Field() => new()
    {
        Name = "Health", ValueKind = ValueKind.Int32,
        Recipe = new() { Kind = AddressKind.Pattern, Module = "game.exe", Pattern = "10 21 32 43 54 65 76 87 98 A9 BA CB DC ED FE 0F ?? ?? ?? ??", PatternOffset = 16 }
    };

    private sealed class FakeSession : IMemorySession
    {
        public MemoryStatus? MemoryState { get; private set; } = new(Guid.NewGuid(), 123, "x64", true, true, false, "game.exe");
        public int Reads, Writes, Resolves;
        public string Value = "50";
        public string? ResolveError;
        public bool ChangeAfterResolve;
        public Task AttachMemoryAsync(ProcessEntry target) => throw new NotSupportedException();
        public Task<MemoryValue> ReadMemoryAsync(MemoryReadRequest request) { Reads++; return Task.FromResult(new MemoryValue(request.Address, Value, request.ValueKind)); }
        public Task<OperationResult> WriteMemoryAsync(MemoryWriteRequest request) { Writes++; return Task.FromResult(new OperationResult(true)); }
        public Task<ResolvedAddress> ResolveAsync(AddressRecipe recipe)
        {
            Resolves++;
            if (ResolveError is not null) throw new InvalidOperationException(ResolveError);
            Guid id = MemoryState!.SessionId!.Value;
            if (ChangeAfterResolve) MemoryState = MemoryState with { SessionId = Guid.NewGuid() };
            return Task.FromResult(new ResolvedAddress(0x1000, id));
        }
    }
}
