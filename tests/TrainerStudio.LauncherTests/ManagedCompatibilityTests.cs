using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class ManagedCompatibilityTests
{
    [Fact]
    public void ManagedEligibilityRequiresUnchangedScriptAndNamedTypedRoute()
    {
        var field = Field();
        var control = Control(field);
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        Assert.False(TrainerCompatibility.IsSignatureField(field));
        Assert.True(TrainerCompatibility.IsManagedField(field));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { Script = control.Script + " // edit" }));
        field.Managed!.FieldPath[0].Name = "DifferentAuthoringField";
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        control.UpdateCompatibility!.Fields[0].Managed!.FieldPath[0].Name = "ChangedSnapshot";
        Assert.False(TrainerCompatibility.CanRevalidate(control));
        TrainerCompatibility.ValidateManifest(control.UpdateCompatibility);
    }

    [Fact]
    public void ManagedManifestsDoNotAuthorizeNumericControlsWithoutManagedOperations()
    {
        var field = Field();
        Assert.Null(TrainerCompatibility.Create(new TrainerControl { Kind = ControlKind.Button }, [field]));
    }

    [Theory]
    [InlineData("absolute-module")]
    [InlineData("deep-path")]
    [InlineData("type-mismatch")]
    [InlineData("boolean-enum")]
    [InlineData("invalid-bounds")]
    public void InvalidManagedRoutesOrTypesCannotBecomeEligible(string defect)
    {
        var field = Field();
        switch (defect)
        {
            case "absolute-module": field.Managed!.Module = @"C:\Other\Game.dll"; break;
            case "deep-path": field.Managed!.FieldPath = Enumerable.Repeat(field.Managed.FieldPath[0], 13).ToList(); break;
            case "type-mismatch": field.ValueKind = ValueKind.Float64; break;
            case "boolean-enum": field.Managed!.IsBoolean = true; field.Managed.EnumTypeName = "Game.Kind"; break;
            case "invalid-bounds": field.Maximum = "not a number"; break;
        }
        Assert.Throws<ArgumentException>(() => TrainerCompatibility.ValidateField(field));
        Assert.False(TrainerCompatibility.IsManagedField(field));
        Assert.Null(TrainerCompatibility.Create(new TrainerControl { Kind = ControlKind.Script }, [field]));
    }

    [Fact]
    public async Task ManagedPreflightUsesAtomicReadAndNeverLeaksAnAddress()
    {
        var field = Field(); field.Managed!.IsReadOnly = true;
        var session = new FakeSession();
        await TrainerCompatibilityChecks.RevalidateAsync(Control(field), session);
        var request = Assert.Single(session.ManagedReads);
        Assert.Equal(ManagedFieldOperation.Read, request.Operation);
        Assert.Equal(session.MemoryState!.SessionId, request.SessionId);
        Assert.True(request.Recipe.IsReadOnly);
        Assert.Equal("0", request.Minimum); Assert.Equal("100", request.Maximum);
        Assert.Equal(0, session.RawReads + session.RawResolves + session.Writes);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("field")]
    [InlineData("type")]
    [InlineData("boolean")]
    [InlineData("bounds")]
    public async Task WrongManagedResponseCannotPassPreflight(string fault)
    {
        var session = new FakeSession { Fault = fault };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TrainerCompatibilityChecks.RevalidateAsync(Control(Field()), session));
        Assert.Contains("No action was run", error.Message);
        Assert.Equal(0, session.RawReads + session.RawResolves + session.Writes);
    }

    [Fact]
    public async Task BooleanFieldsReadCanonicalBooleansAndRejectInvalidValues()
    {
        var field = Field();
        field.ValueKind = ValueKind.UInt8; field.Minimum = "false"; field.Maximum = "true";
        field.Managed!.ValueKind = ValueKind.UInt8; field.Managed.IsBoolean = true; field.Managed.FieldPath[0].FieldType = "System.Boolean";
        var session = new FakeSession { Value = "true" };
        await TrainerCompatibilityChecks.RevalidateAsync(Control(field), session);
        TrainerCompatibility.ValidateObservation(field, "false");
        Assert.Throws<InvalidOperationException>(() => TrainerCompatibility.ValidateObservation(field, "2"));
        field.Maximum = "false";
        Assert.Throws<InvalidOperationException>(() => TrainerCompatibility.ValidateObservation(field, "true"));
    }

    [Fact]
    public void ExistingNumericManifestHashesIgnoreTheNewNullManagedProperty()
    {
        var field = new TrainerHelperField { Name = "Value", Recipe = new() { Kind = AddressKind.Pattern, Module = "Game.dll",
            Pattern = "01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10 ?? ?? ?? ??", PatternOffset = 16 } };
        var control = Control(field);
        string oldFieldsJson = JsonSerializer.Serialize(new[] { new { field.Id, field.Name, field.ValueKind, field.Recipe, field.Minimum, field.Maximum } }, JsonDefaults.Options);
        string oldHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(oldFieldsJson)));
        Assert.Equal(oldHash, control.UpdateCompatibility!.FieldsSha256);
        Assert.True(TrainerCompatibility.CanRevalidate(control));
    }

    private static TrainerControl Control(TrainerHelperField field)
    {
        var control = new TrainerControl { Kind = ControlKind.Script, Script = "Log(\"Synthetic generated action\");" };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.NotNull(control.UpdateCompatibility);
        return control;
    }

    private static TrainerHelperField Field() => new()
    {
        Name = "Health", Minimum = "0", Maximum = "100", ValueKind = ValueKind.Int32,
        Managed = new() { Module = "Game.dll", TypeName = "Game.World", StaticField = "Player", StaticFieldType = "Game.Character", ValueKind = ValueKind.Int32,
            FieldPath = [new() { DeclaringModule = "Game.dll", DeclaringType = "Game.Character", Name = "health", FieldType = "System.Int32" }] }
    };

    private sealed class FakeSession : IMemorySession
    {
        public MemoryStatus? MemoryState { get; } = new(Guid.NewGuid(), 123, "x64", true, true, false, "Game.exe");
        public List<ManagedFieldRequest> ManagedReads { get; } = [];
        public string? Fault;
        public string Value = "50";
        public int RawReads, RawResolves, Writes;
        public Task AttachMemoryAsync(ProcessEntry target) => throw new NotSupportedException();
        public Task<MemoryValue> ReadMemoryAsync(MemoryReadRequest request) { RawReads++; throw new InvalidOperationException("A managed field must not use raw memory reads."); }
        public Task<OperationResult> WriteMemoryAsync(MemoryWriteRequest request) { Writes++; throw new InvalidOperationException("Preflight must not write."); }
        public Task<ResolvedAddress> ResolveAsync(AddressRecipe recipe) { RawResolves++; throw new InvalidOperationException("Managed addresses must not escape the pause."); }
        public Task<ManagedFieldValue> ReadManagedAsync(ManagedFieldRequest request)
        {
            ManagedReads.Add(request);
            var recipe = request.Recipe;
            string name = recipe.TypeName + "." + recipe.StaticField + string.Concat(recipe.FieldPath.Select(step => "." + step.Name));
            return Task.FromResult(new ManagedFieldValue(Fault == "bounds" ? "101" : Value, null,
                Fault == "type" ? ValueKind.Float64 : recipe.ValueKind, Fault == "boolean" ? !recipe.IsBoolean : recipe.IsBoolean,
                Fault == "field" ? "Other" : name, Fault == "session" ? Guid.NewGuid() : MemoryState!.SessionId!.Value));
        }
    }
}
