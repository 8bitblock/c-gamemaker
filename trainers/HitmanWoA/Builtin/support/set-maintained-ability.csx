T SetMaintainedAbility<T>(string property, T value)
{
    var request = new GlacierRequest(GlacierOperation.SetProperty, "HITMAN3.exe", "{{TARGET_SHA256}}",
        new GlacierEntitySelector(GlacierEntityKind.Player), "trainer.MaintainedAbility",
        JsonSerializer.SerializeToElement(new { property, value }));
    var result = Api.Glacier(request);
    if (!result.Confirmed || result.Entity == null || !result.Entity.Properties.TryGetValue(property, out var actual))
        throw new InvalidOperationException("The ability was not confirmed. Use the updated WOA trainer and check the current mission.");
    return actual.As<T>();
}
