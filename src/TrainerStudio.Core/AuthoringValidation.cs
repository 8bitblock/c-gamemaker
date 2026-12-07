namespace TrainerStudio.Core;

public static class AuthoringValidation
{
    public static int RequiredSchema(GameProfile profile) => profile.Files?.Count > 0 ? 3 : profile.Adapters?.Count > 0 || (profile.Controls ?? []).Any(c => c is not null && (c.ActionDefinition is not null || c.Parameters?.Count > 0 || c.TimeoutSeconds != 30)) ||
        (profile.Helpers ?? []).Where(h => h is not null).SelectMany(h => h.Fields ?? []).Concat((profile.Controls ?? []).Where(c => c?.UpdateCompatibility is not null).SelectMany(c => c.UpdateCompatibility!.Fields ?? []))
            .Any(f => f?.Managed?.FieldPath?.Any(step => step is not null && (int)step.Kind != 0) == true) ? 2 : 1;

    public static void Validate(GameProfile profile)
    {
        try
        {
            if (profile is null || profile.Controls is null || profile.Controls.Any(control => control is null))
                throw new ArgumentException("The project and its controls are required.");
            if (profile.Adapters is null || profile.Adapters.Count > 16 || profile.Adapters.Any(a => a is null) ||
                profile.Adapters.Select(a => a.Id).Distinct().Count() != profile.Adapters.Count || profile.Adapters.Count(a => a.LaunchEnabled) > 1)
                throw new ArgumentException("Use distinct adapters and enable at most one adapter for launching.");
            foreach (var adapter in profile.Adapters) AdapterValidation.Validate(adapter);
            if (profile.GameDiscovery is not null) GameDiscoveryPaths.Validate(profile.GameDiscovery);
            ProjectFileStore.Validate(profile.Files);
            AdapterLaunch.FindProjectLauncher(profile);
            foreach (var control in profile.Controls)
            {
                ScriptInputValidation.ValidateControl(control);
                VisualActionValidation.Validate(control.ActionDefinition);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        { throw new InvalidDataException("The saved action, input, or adapter settings are invalid: " + ex.Message, ex); }
    }
}
