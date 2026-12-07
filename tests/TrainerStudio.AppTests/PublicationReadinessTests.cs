using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public class PublicationReadinessTests
{
    private static GameProfile Profile() => new() { DisplayName = "Test", ExecutablePath = @"C:\Games\Test.exe", ExpectedSha256 = new string('A', 64), Controls = [new() { Name = "Value", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "Test.dll" } }] };
    [Fact]
    public void ReportsAddedChangedRemovedAndUnchangedControlsWithoutExecutingScripts()
    {
        var profile = Profile(); var original = profile.Controls[0];
        var changed = original with { Id = Guid.NewGuid(), Name = "Change me" };
        var removed = original with { Id = Guid.NewGuid(), Name = "Remove me" };
        var snapshot = new PublishedTrainerSnapshot { PublishedAt = DateTimeOffset.UtcNow, Profile = profile with { Controls = [original, changed, removed] } };
        profile.Controls = [original, changed with { Value = "123" }, new() { Kind = ControlKind.Script, Name = "Added script", Script = "throw new Exception();" }];
        var report = PublicationReadiness.Assess(profile, snapshot, profile.ExpectedSha256);
        Assert.Equal(new[] { "Unchanged", "Changed", "Added", "Removed" }, report.Controls.Select(r => r.Change));
        Assert.True(report.CanPublish);
        Assert.All(report.Controls.Take(3), row => Assert.Equal("Not checked against a process", row.Validation));
    }
    [Fact]
    public void ChangedBuildAndSessionOnlyRecipesAreReportedAsNotPublishable()
    {
        var profile = Profile(); profile.Controls[0].Recipe = new() { Kind = AddressKind.Absolute, Address = 1234, SessionId = Guid.NewGuid() };
        var report = PublicationReadiness.Assess(profile, null, new string('B', 64));
        Assert.False(report.CanPublish); Assert.Contains("not accepted", report.BuildStatus);
        Assert.Contains("session-only", report.Controls[0].Readiness);
    }
    [Fact]
    public void ImportedUnacceptedBuildDoesNotHideControlRecipeFailures()
    {
        var profile = Profile(); profile.ExpectedSha256 = null;
        profile.Controls[0].Recipe = new() { Kind = AddressKind.Absolute, Address = 0 };
        var report = PublicationReadiness.Assess(profile, null, new string('A', 64));
        Assert.False(report.CanPublish);
        Assert.Contains("not accepted", report.Blocker!);
        Assert.Contains("session-only", report.Controls[0].Readiness);
    }
    [Fact]
    public void MissingIconBlocksAnOtherwisePublishableAcceptedBuild()
    {
        var profile = Profile();
        profile.IconPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.png");
        var report = PublicationReadiness.Assess(profile, null, profile.ExpectedSha256);
        Assert.False(report.CanPublish);
        Assert.Contains("icon no longer exists", report.Blocker!);
        Assert.Contains("Accepted build matches", report.BuildStatus);
    }
    [Fact]
    public void UnsupportedIconBlocksPublicationWithoutClaimingBuildMismatch()
    {
        string path = Path.Combine(Path.GetTempPath(), "TrainerStudio-Readiness-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            var profile = Profile(); profile.IconPath = path;
            var report = PublicationReadiness.Assess(profile, null, profile.ExpectedSha256);
            Assert.False(report.CanPublish);
            Assert.Contains("custom icon", report.Blocker!);
            Assert.Contains("Accepted build matches", report.BuildStatus);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
    [Theory]
    [InlineData(ValueKind.Int8, "128")]
    [InlineData(ValueKind.UInt8, "-1")]
    [InlineData(ValueKind.Int16, "32768")]
    [InlineData(ValueKind.UInt16, "65536")]
    [InlineData(ValueKind.Int32, "abc")]
    [InlineData(ValueKind.UInt32, "4294967296")]
    [InlineData(ValueKind.Int64, "9223372036854775808")]
    [InlineData(ValueKind.UInt64, "18446744073709551616")]
    [InlineData(ValueKind.Float32, "abc")]
    [InlineData(ValueKind.Float64, "abc")]
    public void InvalidOrOverflowingControlValuesBlockPublication(ValueKind kind, string value)
    {
        var profile = Profile(); profile.Controls[0].ValueKind = kind; profile.Controls[0].Value = value;
        var report = PublicationReadiness.Assess(profile, null, profile.ExpectedSha256);
        Assert.False(report.CanPublish);
        Assert.Contains("invalid " + kind + " value", report.Blocker!);
        Assert.Contains("invalid " + kind + " value", report.Controls[0].Readiness);
    }
    [Theory]
    [InlineData(ControlKind.Watch)]
    [InlineData(ControlKind.Script)]
    public void ReadOnlyAndScriptControlsDoNotRequireNumericStoredValues(ControlKind kind)
    {
        var profile = Profile(); profile.Controls[0].Kind = kind; profile.Controls[0].Value = "Not a numeric write";
        var report = PublicationReadiness.Assess(profile, null, profile.ExpectedSha256);
        Assert.True(report.CanPublish);
    }
    [Theory]
    [InlineData(ValueKind.Int32, "11", 0, 10, 1, "within its bounds")]
    [InlineData(ValueKind.Int32, "3", 0, 10, 2, "does not match its step")]
    [InlineData(ValueKind.Int32, "1", 0.5, 10, 1, "whole-number")]
    [InlineData(ValueKind.Int32, "1", 0, 10.5, 1, "whole-number")]
    [InlineData(ValueKind.Int32, "1", 0, 10, 0.5, "whole-number")]
    [InlineData(ValueKind.UInt8, "1", -1, 100, 1, "outside the UInt8 range")]
    [InlineData(ValueKind.Int8, "1", 0, 128, 1, "outside the Int8 range")]
    [InlineData(ValueKind.Float32, "1e39", 0, 1e40, 1e39, "finite slider default")]
    [InlineData(ValueKind.Float64, "NaN", 0, 10, 1, "finite slider default")]
    public void InvalidSliderDefaultsBoundsAndStepsBlockPublication(ValueKind kind, string value, double minimum, double maximum, double step, string error)
    {
        var profile = Profile();
        profile.Controls[0] = profile.Controls[0] with { Kind = ControlKind.Slider, ValueKind = kind, Value = value, Minimum = minimum, Maximum = maximum, Step = step };
        var report = PublicationReadiness.Assess(profile, null, profile.ExpectedSha256);
        Assert.False(report.CanPublish); Assert.Contains(error, report.Blocker!);
    }
    [Theory]
    [InlineData(ValueKind.Int8, "72", -128, 127, 200)]
    [InlineData(ValueKind.Float32, "0.3", 0, 1, 0.1)]
    [InlineData(ValueKind.Float64, "-0.5", -1, 1, 0.25)]
    public void ValidIntegerAndFloatingPointSlidersRemainPublishable(ValueKind kind, string value, double minimum, double maximum, double step)
    {
        var profile = Profile();
        profile.Controls[0] = profile.Controls[0] with { Kind = ControlKind.Slider, ValueKind = kind, Value = value, Minimum = minimum, Maximum = maximum, Step = step };
        Assert.True(PublicationReadiness.Assess(profile, null, profile.ExpectedSha256).CanPublish);
    }
    [Fact]
    public void SessionIdsAndCopiedIconsDoNotAppearAsPublicationChanges()
    {
        string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ReadinessTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var profile = Profile(); profile.IconPath = Path.Combine(root, "source.png"); File.WriteAllBytes(profile.IconPath, [1, 2, 3]);
            profile.Controls[0].Recipe.SessionId = Guid.NewGuid();
            var copy = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(profile, JsonDefaults.Options), JsonDefaults.Options)!;
            copy.IconPath = Path.Combine(root, "published.png"); File.Copy(profile.IconPath, copy.IconPath); copy.Controls[0].Recipe.SessionId = null;
            var report = PublicationReadiness.Assess(profile, new() { Profile = copy }, profile.ExpectedSha256);
            Assert.Contains("settings unchanged", report.Changes); Assert.Equal("Unchanged", report.Controls[0].Change);
        }
        finally
        {
            string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.ReadinessTests")) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
        }
    }
}
