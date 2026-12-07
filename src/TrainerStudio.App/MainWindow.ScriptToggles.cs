using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private readonly ScriptToggleTracker scriptToggles = new();
    private readonly SemaphoreSlim scriptActionGate = new(1, 1);
    private ICSharpCode.AvalonEdit.TextEditor ActiveScriptEditor => ScriptSourceTabs.SelectedIndex == 1 ? ScriptOffEditor : ScriptEditor;

    private void ResetControlStates()
    {
        controlStates.Clear();
        scriptToggles.Reset();
    }

    private static string ToggleStatusText(ControlState state) => state.Busy ? "Applying… · state unknown" :
        !state.StateKnown ? "State unknown · " + (state.Error ?? "choose On or Off") :
        $"Last applied: {(state.Enabled ? "On" : "Off")}" + (state.AppliedAt is { } time ? " · " + time.LocalDateTime.ToString("t") : "");

    private void CompleteMakerToggle(ScriptStatus status)
    {
        if (scriptToggles.Complete(status) is not { } completed) return;
        controlStates[completed.ControlId] = completed;
        RenderControls();
    }

    private async Task StartMakerScriptAsync(TrainerControl control, RpcClient worker, Guid? identity, Guid profileId, bool? desired = null, IReadOnlyDictionary<string, string>? inputs = null)
    {
        await scriptActionGate.WaitAsync();
        try
        {
            Check();
            ScriptInputValidation.ValidateControl(control);
            var validatedInputs = ScriptInputValidation.Resolve(control.Parameters, inputs);
            var status = await worker.InvokeAsync<ScriptStatus>("script.status");
            Check();
            if (status.Running || scriptToggles.Snapshot().Any(state => state.Busy))
                throw new InvalidOperationException("A script is already running. Wait for it to finish or stop it before applying another action.");
            bool toggle = control.Kind == ControlKind.ScriptToggle;
            bool enabled = toggle && scriptToggles.DesiredState(control.Id, desired);
            string source = toggle && !enabled ? control.DisableScript : control.Script;
            if (string.IsNullOrWhiteSpace(source)) throw new InvalidOperationException("Save a script for this action first. Script toggles require both On and Off sources.");
            Guid runId = Guid.NewGuid();
            if (toggle)
            {
                controlStates[control.Id] = scriptToggles.Begin(control.Id, runId, enabled);
                RenderControls();
            }
            try
            {
                var profile = RequireProfile();
                var result = await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(source, control.TimeoutSeconds, runId,
                    validatedInputs, control.Parameters, profile.Adapters, profile.ExpectedSha256 == currentFingerprint ? currentFingerprint : null, Assets: ProjectFileStore.CreateContext(profile)));
                if (!result.Success) throw new InvalidOperationException(result.Message);
                Notify((toggle ? (enabled ? "Applying On: " : "Applying Off: ") : "Script started: ") + control.Name);
            }
            catch (Exception ex)
            {
                if (toggle) CompleteMakerToggle(new(false, "failed", ex.GetBaseException().Message, runId));
                throw;
            }
        }
        finally { scriptActionGate.Release(); }

        void Check()
        {
            if (!ProfileAttached || selectedProfile?.Id != profileId || !ReferenceEquals(worker, session.Trainer) || session.MemoryState?.SessionId != identity)
                throw new InvalidOperationException("The project or attachment changed. Apply the action again in the intended game.");
        }
    }
}
