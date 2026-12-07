using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedDiscoveryObservationTests
{
    [Fact]
    public void ExplicitReadsNormalizeAndCompareWithTheImmediatelyPreviousRead()
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate();
        var session = Guid.NewGuid();
        Assert.Equal("Not read", observation.Display);

        observation.Record(candidate, Value(candidate, session, "00100"));
        Assert.Equal("100 (first read)", observation.Display);
        observation.Record(candidate, Value(candidate, session, "90"));
        Assert.Equal("100 → 90", observation.Display);
        observation.Record(candidate, Value(candidate, session, "80"));
        Assert.Equal("90 → 80", observation.Display);
        observation.Record(candidate, Value(candidate, session, "080"));
        Assert.Equal("80 (unchanged)", observation.Display);
        Assert.Contains("not confirmation", observation.Detail);
        Assert.Contains("different runtime object", observation.Detail);
    }

    [Fact]
    public void ANewCandidateOrAttachmentStartsANewBaseline()
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate();
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        observation.Record(candidate, Value(candidate, firstSession, "100"));
        observation.Record(candidate, Value(candidate, secondSession, "50"));
        Assert.Equal("50 (first read)", observation.Display);
        var otherCandidate = candidate with { Id = Guid.NewGuid() };
        observation.Record(otherCandidate, Value(otherCandidate, secondSession, "20"));
        Assert.Equal("20 (first read)", observation.Display);
        observation.Record(candidate, Value(candidate, secondSession, "10"));
        Assert.Equal("10 (first read)", observation.Display);
    }

    [Theory]
    [InlineData("module")]
    [InlineData("root-type")]
    [InlineData("declaring-module")]
    [InlineData("declaring-type")]
    [InlineData("field-type")]
    [InlineData("enum")]
    [InlineData("readonly")]
    public void MutatingRecipeIdentityCannotReuseTheOldBaselineEvenWhenDisplayPathMatches(string change)
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate();
        var session = Guid.NewGuid();
        observation.Record(candidate, Value(candidate, session, "100"));
        switch (change)
        {
            case "module": candidate.Recipe.Module = "Other.dll"; break;
            case "root-type": candidate.Recipe.StaticFieldType = "Game.OtherPlayer"; break;
            case "declaring-module": candidate.Recipe.FieldPath[0].DeclaringModule = "Other.dll"; break;
            case "declaring-type": candidate.Recipe.FieldPath[0].DeclaringType = "Game.OtherPlayer"; break;
            case "field-type": candidate.Recipe.FieldPath[0].FieldType = "Game.HealthKind"; break;
            case "enum": candidate.Recipe.EnumTypeName = "Game.HealthKind"; break;
            case "readonly": candidate.Recipe.IsReadOnly = true; break;
        }
        observation.Record(candidate, Value(candidate, session, "50"));
        Assert.Equal("50 (first read)", observation.Display);
    }

    [Theory]
    [InlineData("empty-session")]
    [InlineData("value-kind")]
    [InlineData("boolean-kind")]
    [InlineData("wrong-field")]
    [InlineData("wrong-field-case")]
    [InlineData("candidate-kind")]
    [InlineData("candidate-boolean")]
    [InlineData("invalid-value")]
    [InlineData("overflow")]
    public void InvalidReadClearsThePreviousObservationAndCannotBecomeABaseline(string fault)
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate();
        var session = Guid.NewGuid();
        observation.Record(candidate, Value(candidate, session, "100"));
        var badCandidate = candidate;
        var badValue = Value(candidate, session, "50");
        switch (fault)
        {
            case "empty-session": badValue = badValue with { SessionId = Guid.Empty }; break;
            case "value-kind": badValue = badValue with { ValueKind = ValueKind.Float32 }; break;
            case "boolean-kind": badValue = badValue with { IsBoolean = true }; break;
            case "wrong-field": badValue = badValue with { Field = "Game.World.Player.other" }; break;
            case "wrong-field-case": badValue = badValue with { Field = badValue.Field.ToUpperInvariant() }; break;
            case "candidate-kind": badCandidate = candidate with { ValueKind = ValueKind.Float32 }; break;
            case "candidate-boolean": badCandidate = candidate with { IsBoolean = true }; break;
            case "invalid-value": badValue = badValue with { Value = "not a number" }; break;
            case "overflow": badValue = badValue with { Value = "2147483648" }; break;
        }
        Assert.ThrowsAny<Exception>(() => observation.Record(badCandidate, badValue));
        Assert.Equal("Not read", observation.Display);
        observation.Record(candidate, Value(candidate, session, "40"));
        Assert.Equal("40 (first read)", observation.Display);
    }

    [Fact]
    public void BooleansNormalizeAndLargeIntegersKeepTheirFullPrecision()
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate(ValueKind.UInt8, isBoolean: true);
        var session = Guid.NewGuid();
        observation.Record(candidate, Value(candidate, session, " 1 "));
        Assert.Equal("true (first read)", observation.Display);
        observation.Record(candidate, Value(candidate, session, "TRUE"));
        Assert.Equal("true (unchanged)", observation.Display);
        observation.Record(candidate, Value(candidate, session, "0"));
        Assert.Equal("true → false", observation.Display);

        candidate = Candidate(ValueKind.UInt64);
        observation.Record(candidate, Value(candidate, session, "18446744073709551615"));
        observation.Record(candidate, Value(candidate, session, "18446744073709551614"));
        Assert.Equal("18446744073709551615 → 18446744073709551614", observation.Display);
    }

    [Fact]
    public void FloatingPointFormattingDoesNotCreateFalseChangesAndNonfiniteValuesAreRejected()
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate(ValueKind.Float64);
        var session = Guid.NewGuid();
        observation.Record(candidate, Value(candidate, session, "1e2"));
        observation.Record(candidate, Value(candidate, session, "100.000"));
        Assert.Equal("100 (unchanged)", observation.Display);
        Assert.Throws<FormatException>(() => observation.Record(candidate, Value(candidate, session, "NaN")));
        Assert.Equal("Not read", observation.Display);
    }

    [Fact]
    public void StaticScalarPathsAndClearWorkWithoutAFieldPath()
    {
        var observation = new ManagedDiscoveryObservation();
        var candidate = Candidate();
        candidate.Recipe.FieldPath.Clear();
        candidate.Recipe.StaticField = "Score";
        candidate.Recipe.StaticFieldType = "System.Int32";
        var session = Guid.NewGuid();
        observation.Record(candidate, Value(candidate, session, "100") with { PreviousValue = "999" });
        Assert.Equal("100 (first read)", observation.Display);
        observation.Clear();
        Assert.Equal("Not read", observation.Display);
        observation.Record(candidate, Value(candidate, session, "80"));
        Assert.Equal("80 (first read)", observation.Display);
    }

    private static ManagedFieldCandidate Candidate(ValueKind kind = ValueKind.Int32, bool isBoolean = false)
    {
        string type = isBoolean ? "System.Boolean" : kind switch
        {
            ValueKind.UInt8 => "System.Byte", ValueKind.UInt64 => "System.UInt64",
            ValueKind.Float64 => "System.Double", _ => "System.Int32"
        };
        var recipe = new ManagedFieldRecipe
        {
            Module = "Game.dll", TypeName = "Game.World", StaticField = "Player", StaticFieldType = "Game.Player",
            ValueKind = kind, IsBoolean = isBoolean,
            FieldPath = [new() { DeclaringModule = "Game.dll", DeclaringType = "Game.Player", Name = "health", FieldType = type }]
        };
        return new(Guid.NewGuid(), "Health", "World → Player → health", kind, isBoolean, false, true, recipe, "Metadata candidate");
    }

    private static ManagedFieldValue Value(ManagedFieldCandidate candidate, Guid session, string value) =>
        new(value, null, candidate.Recipe.ValueKind, candidate.Recipe.IsBoolean,
            candidate.Recipe.TypeName + "." + candidate.Recipe.StaticField +
            (candidate.Recipe.FieldPath.Count == 0 ? "" : "." + string.Join(".", candidate.Recipe.FieldPath.Select(step => step.Name))), session);
}
