using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private CompletionWindow? scriptCompletion;
    private readonly ScriptCompletionService scriptLanguage = new();
    private CancellationTokenSource? scriptCompletionCancellation;
    private long scriptCompletionVersion;
    private int scriptCompletionPosition;
    private const string CompletionHint = "Ctrl+Space: suggestions · Tab / Enter: accept · Esc: dismiss · Type . to explore members";
    private sealed record DiagnosticItem(ScriptDiagnostic Diagnostic)
    {
        public string Label => $"{Diagnostic.Severity} ({Diagnostic.Line},{Diagnostic.Column}): {Diagnostic.Message}";
    }
    private void InitializeScriptEditor()
    {
        var highlighting = HighlightingManager.Instance.GetDefinition("C#");
        foreach (var color in highlighting.NamedHighlightingColors)
        {
            string name = color.Name ?? "";
            string hex = name.Contains("Comment", StringComparison.OrdinalIgnoreCase) ? "#90B884" :
                name.Contains("String", StringComparison.OrdinalIgnoreCase) || name.Contains("Char", StringComparison.OrdinalIgnoreCase) ? "#E6B98C" :
                name.Contains("Number", StringComparison.OrdinalIgnoreCase) || name.Contains("Digit", StringComparison.OrdinalIgnoreCase) ? "#B5CEA8" :
                name.Contains("Keyword", StringComparison.OrdinalIgnoreCase) || name.Contains("Modifier", StringComparison.OrdinalIgnoreCase) ? "#C8A7E8" : "#88CFE8";
            color.Foreground = new SimpleHighlightingBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        ScriptEditor.SyntaxHighlighting = SourceEditor.SyntaxHighlighting = highlighting;
        ScriptOffEditor.SyntaxHighlighting = highlighting;
        foreach (var editor in new[] { ScriptEditor, ScriptOffEditor })
        {
            editor.Options.ConvertTabsToSpaces = true;
            editor.Options.IndentationSize = 4;
            editor.TextArea.IndentationStrategy = new ICSharpCode.AvalonEdit.Indentation.CSharp.CSharpIndentationStrategy(editor.Options);
            editor.TextChanged += (_, _) => { ScriptDiagnostics.ItemsSource = null; CancelScriptCompletionRequest(); ScheduleEditorScriptInputs(); };
            editor.Document.Changing += (_, e) =>
            {
                if (e.RemovalLength > 1 || e.InsertionLength > 1) CloseScriptCompletion();
            };
            editor.TextArea.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    CloseScriptCompletion(); _ = ShowScriptCompletionAsync(explicitRequest: true); e.Handled = true;
                }
                else if (e.Key == Key.Escape) CloseScriptCompletion();
                else if (e.Key is Key.Back or Key.Delete) CloseScriptCompletion();
            };
            editor.TextArea.KeyUp += (_, e) =>
            {
                if (e.Key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None && editor.SelectionLength == 0)
                    _ = ShowScriptCompletionAsync(explicitRequest: false);
            };
            editor.TextArea.TextEntered += (_, e) =>
            {
                if (scriptCompletion is { } popup && popup.CompletionList.SelectedItem is null) CloseScriptCompletion();
                if (scriptCompletion is null && e.Text.Length == 1 && (char.IsLetter(e.Text[0]) || e.Text[0] is '_' or '.'))
                    _ = ShowScriptCompletionAsync(explicitRequest: false);
            };
            editor.TextArea.TextEntering += (_, e) =>
            {
                // Only Tab, Enter, or a clicked item accepts a suggestion. Punctuation
                // should never replace an identifier merely because a popup is visible.
                if (scriptCompletion is not null && e.Text.Length > 0 && !char.IsLetterOrDigit(e.Text[0]) && e.Text[0] != '_')
                    CloseScriptCompletion();
            };
            editor.TextArea.Caret.PositionChanged += (_, _) =>
            {
                if (scriptCompletionCancellation is not null && editor.CaretOffset != scriptCompletionPosition)
                    CancelScriptCompletionRequest();
            };
            editor.LostKeyboardFocus += (_, _) =>
            {
                CancelScriptCompletionRequest();
                // AvalonEdit keeps its popup open while the user clicks a suggestion.
                // Its CloseOnFocusLost handler handles focus outside both surfaces.
            };
            editor.IsVisibleChanged += (_, _) => { if (!editor.IsVisible) CloseScriptCompletion(); };
            editor.IsEnabledChanged += (_, _) => { if (!editor.IsEnabled) CloseScriptCompletion(); };
        }
        ScriptSourceTabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, ScriptSourceTabs)) return;
            ScriptDiagnostics.ItemsSource = null;
            CloseScriptCompletion();
        };
        scriptInputsTimer.Tick += (_, _) => RefreshEditorScriptInputs();
        Closed += (_, _) => { scriptInputsTimer.Stop(); CloseScriptCompletion(); scriptLanguage.Dispose(); };
    }
    private void CancelScriptCompletionRequest()
    {
        ++scriptCompletionVersion;
        scriptCompletionCancellation?.Cancel();
        scriptCompletionCancellation = null;
        ScriptCompletionStatus.Text = CompletionHint;
    }
    private void CloseScriptCompletion()
    {
        CancelScriptCompletionRequest();
        scriptCompletion?.Close();
    }
    private async Task ShowScriptCompletionAsync(bool explicitRequest)
    {
        CancelScriptCompletionRequest();
        var editor = ActiveScriptEditor;
        if (!editor.IsKeyboardFocusWithin || !editor.IsVisible || !editor.IsEnabled || closing) return;
        using var cancellation = new CancellationTokenSource();
        scriptCompletionCancellation = cancellation;
        long version = scriptCompletionVersion;
        string code = editor.Text;
        int position = scriptCompletionPosition = editor.CaretOffset;
        var owner = editorProfileId;
        try
        {
            if (!explicitRequest && (position == 0 || code[position - 1] != '.')) await Task.Delay(50, cancellation.Token);
            ScriptCompletionStatus.Text = "Finding C# suggestions…";
            var assets = selectedProfile is { } profile ? ProjectFileStore.CreateContext(profile) : null;
            var result = await Task.Run(() => scriptLanguage.GetCompletionsAsync(code, position, cancellation.Token, assets, includeDescriptions: false), cancellation.Token);
            if (cancellation.IsCancellationRequested || version != scriptCompletionVersion || owner != editorProfileId ||
                !ReferenceEquals(editor, ActiveScriptEditor) || editor.Text != code || editor.CaretOffset != position || !editor.IsKeyboardFocusWithin ||
                !editor.IsVisible || !editor.IsEnabled || closing || closed) return;
            if (result is null || result.Items.Count == 0)
            {
                ScriptCompletionStatus.Text = explicitRequest ? "No suggestions here. Check your using / #r declarations or Compile for errors." : CompletionHint;
                return;
            }
            var popup = new CompletionWindow(editor.TextArea)
            {
                StartOffset = result.Start, EndOffset = result.Start + result.Length,
                CloseWhenCaretAtBeginning = false, Width = 360, MaxHeight = 300,
                Background = (Brush)FindResource("PanelBrush"),
                Foreground = Brushes.WhiteSmoke, FontFamily = new FontFamily("Consolas"), FontSize = 13
            };
            var detailCancellation = new CancellationTokenSource();
            var detailToken = detailCancellation.Token;
            foreach (var item in result.Items) popup.CompletionList.CompletionData.Add(new ApiCompletion(item,
                () => Task.Run(() => scriptLanguage.GetDescriptionAsync(item.DetailId!, detailToken), detailToken)));
            scriptCompletion = popup;
            popup.Closed += (_, _) =>
            {
                detailCancellation.Cancel(); detailCancellation.Dispose();
                if (ReferenceEquals(scriptCompletion, popup)) { scriptCompletion = null; ScriptCompletionStatus.Text = CompletionHint; }
            };
            popup.Show();
            popup.CompletionList.SelectItem(code[result.Start..position]);
            ScriptCompletionStatus.Text = CompletionHint;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version == scriptCompletionVersion && !closed)
                ScriptCompletionStatus.Text = "Suggestions unavailable: " + ex.GetBaseException().Message + " Compile is still available.";
        }
        finally
        {
            if (ReferenceEquals(scriptCompletionCancellation, cancellation)) scriptCompletionCancellation = null;
        }
    }
    private sealed class ApiCompletion(ScriptCompletionItem item, Func<Task<string?>> loadDescription) : ICompletionData
    {
        private TextBlock? description;
        public ImageSource? Image => null;
        public string Text => item.Text;
        public object Content => item.DisplayText;
        public object Description
        {
            get
            {
                if (description is not null) return description;
                description = new TextBlock { Text = string.IsNullOrEmpty(item.Description) ? item.DisplayText : item.Description, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Foreground = Brushes.WhiteSmoke, Background = new SolidColorBrush(Color.FromRgb(32, 35, 38)), Padding = new Thickness(8) };
                if (item.DetailId is not null) _ = LoadDescriptionAsync();
                return description;
            }
        }
        private async Task LoadDescriptionAsync()
        {
            try { if (await loadDescription() is { Length: > 0 } text && description is not null) description.Text = text; }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch { /* Keep the name available when optional detail lookup fails. */ }
        }
        public double Priority => 0;
        public void Complete(TextArea area, ISegment segment, EventArgs args) => area.Document.Replace(segment, item.InsertionText);
    }
    private void ScriptModuleGuide_Click(object sender, RoutedEventArgs e)
    {
        CloseScriptCompletion();
        var guide = new Window
        {
            Owner = this, Title = "Writing a C# module", Width = 770, Height = 650,
            MinWidth = 580, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        guide.Content = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(18),
            FontFamily = new FontFamily("Consolas"), FontSize = 14,
            Text = """
                A module is a saved Script control. You write C# statements in the editor; a Main method or class is not required.

                1. Select your game. Open Workshop → Control builder → New.
                2. Name the control, choose Run or Toggle, and optionally set a hotkey. Click Open script.
                3. Click Starter, or type:

                Cancellation.ThrowIfCancellationRequested();
                var message = "My module is working";
                Log(message);

                4. Click Compile to check errors without running anything.
                5. Attach the game and click Run script. Read the output below the editor.
                6. Click Save to control. Return to the project and click Publish to Launcher. Logs appear in Launcher's results panel.

                FINDING WHAT YOU NEED
                Type a name or press Ctrl+Space for suggestions. Type a dot to explore members: Math.  Cancellation.  AddressKind.
                Use ↑ / ↓ to select an item and read its signature. Tab or Enter inserts it; Escape closes the list. Suggestions never run your code.

                GENERATE YOUR OWN HELPER
                Click Create helper DLL. Maker prepares a typed game API, checks and saves its starter, and focuses the editor while the game can remain closed. No AI, external SDK, or manual export is required. Type game. to see available members. Creation does not run a game action. Resume previous edits restores unfinished work preserved before preparation.
                Helper inspector searches saved signatures, modules, and limitations without executing them. Filter by kind or availability and select a member to read its full details or copy its name/signature. Numeric and Boolean fields on supported CLR static-root paths, including game.Player, use the attached process directly. Strings, collections, supported structs, object references and fields on returned objects use the game-thread runtime. The verified Terraria build loads its runtime on first use after attachment. For Barotrauma, set up the runtime and launch through Maker or Launcher. Discover game API is available for choosing individual managed fields without source/PDB files. Explore selected type paths finds routes to deeper fields. Read selected value checks a live candidate. Choose up to 32 values for a recipe helper, then use Edit helper to create actions.
                For a value found in the scanner, Find pointer paths searches for module-rooted candidates. Save paths, restart, find the value again, and rescan against its new address. A matching path still needs in-game verification.
                The one-click starter references its registered helper DLL. Advanced recipe-helper scripts include their helper source. Use Edit helper to generate actions with update checks: eligible named fields, signatures, and typed values are checked again on changed game builds. Editing generated source removes this eligibility. Changed layouts can still require repairs. Export helper DLL is available for reuse; existing recipe-helper controls must be regenerated after changing their saved definition.

                INPUTS FROM YOUR SCRIPT
                Click + Text input, + Number input, + Slider, + Checkbox or + Dropdown to insert a single declaration. Edit its values in C# and write your logic below it. The input appears automatically; changing it does not execute code. Run uses its prepared value; hotkeys use saved defaults.

                var text = Inputs.Text("text", "", label: "Text");
                var amount = Inputs.Number<int>("amount", 100, label: "Amount");
                var range = Inputs.Slider("range", 15, 0, 100, 1, label: "Range");
                var enabled = Inputs.Toggle("enabled", true, label: "Enabled");
                var mode = Inputs.Choice("mode", "Normal", new[] { "Normal", "Fast" }, label: "Mode");

                Slider arguments are key, default, minimum, maximum and step. Declaration settings must be literals. Use the resulting variable in your game logic.

                THE TRAINER API
                Log(value) — print a message or result.
                Resolve(recipe) — find an address from an AddressRecipe.
                Read<int>(address) — read an integer. Use float or double when appropriate.
                Write<int>(address, value) — write a value.
                ReportState("key", "Label", readBackValue.ToString()) — display a value you have read back in Launcher.
                Api.Managed(request) — atomic named CLR field read/set/add/toggle; generated helpers supply the recipe.
                await Delay(100) — wait 100 milliseconds with cancellation.
                await Repeat(10, 100, () => Log("Tick")) — run ten times, waiting 100 ms between calls. Async callbacks are awaited. Errors stop the sequence.
                if (!await WaitUntil(() => game.Player.Exists(), 10000)) return; — wait up to ten seconds for a read-only condition. Returns false on timeout.
                Cancellation.ThrowIfCancellationRequested() — allow a loop to stop.

                You must first verify the game's address or resolver. Autocomplete knows C# symbols; it does not discover money, health, or other game values for you. A raw address can change after a restart or garbage collection.

                HELPER DLLs
                Put a reference at the top of the script:
                #r "C:/full/path/MyHelper.dll"
                using MyHelperNamespace;

                Public types and members from that DLL are then suggested. For the existing Barotrauma scripts, keep their #r and using Barotrauma.Basic lines and try BasicTrainer. to see the helper's methods. A helper DLL runs in the script worker; referencing a game DLL does not connect its objects to the running game.

                This is script completion, not a full C# project IDE. Use Compile for diagnostics, and a separate C# project when building a helper DLL.
                """
        };
        guide.ShowDialog();
    }
    private void ScriptDiagnostics_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ScriptDiagnostics.SelectedItem is not DiagnosticItem item) return;
        var editor = ActiveScriptEditor;
        int line = Math.Clamp(item.Diagnostic.Line, 1, editor.Document.LineCount);
        var target = editor.Document.GetLineByNumber(line);
        int column = Math.Clamp(item.Diagnostic.Column - 1, 0, target.Length);
        editor.CaretOffset = target.Offset + column;
        editor.ScrollToLine(line); editor.Focus();
    }
    private void ShowScriptDiagnostics(ScriptCompileResult result)
    {
        ScriptDiagnostics.ItemsSource = result.Diagnostics.Select(x => new DiagnosticItem(x)).ToArray();
        ScriptOutput.Text = result.Success ? "Compilation succeeded. No code has been executed." : "Compilation failed. Select a diagnostic to jump to its location.";
    }
}
