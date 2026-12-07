using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private readonly DispatcherTimer scriptInputsTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private ScriptInputPanel? editorScriptInputs;
    private string editorScriptInputsSignature = "";
    private Dictionary<string, string> editorScriptInputContracts = new(StringComparer.Ordinal);

    private void ScheduleEditorScriptInputs()
    {
        if (suppressEditorEvents || closing || closed) return;
        scriptInputsTimer.Stop();
        scriptInputsTimer.Start();
    }

    private void ResetEditorScriptInputs()
    {
        scriptInputsTimer.Stop();
        editorScriptInputs = null;
        editorScriptInputsSignature = "";
        editorScriptInputContracts.Clear();
        ScriptInputsHost.Children.Clear();
        ScriptInputStatus.Text = "";
    }

    private void RefreshEditorScriptInputs()
    {
        scriptInputsTimer.Stop();
        if (suppressEditorEvents || closing || closed || editingControl is null) return;
        if (SelectedControlKind is not (ControlKind.Script or ControlKind.ScriptToggle))
        {
            ResetEditorScriptInputs();
            return;
        }
        try
        {
            var preview = ScriptInputDeclarations.Preview(ScriptEditor.Text,
                SelectedControlKind == ControlKind.ScriptToggle ? ScriptOffEditor.Text : null,
                editingControl.Parameters, editingControl.ScriptDefinesInputs);
            editingControl.ScriptDefinesInputs |= preview.ScriptDefinesInputs;
            RenderEditorScriptInputs(preview.Parameters);
            ScriptInputStatus.Text = "";
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            ResetEditorScriptInputs();
            ScriptInputStatus.Text = error.Message;
        }
    }

    private void RenderEditorScriptInputs(IReadOnlyList<TrainerParameter> definitions)
    {
        string signature = JsonSerializer.Serialize(definitions, JsonDefaults.Options);
        if (signature == editorScriptInputsSignature) return;
        var prepared = editorScriptInputs?.Capture() ?? new Dictionary<string, string>();
        var preserved = new Dictionary<string, string>(StringComparer.Ordinal);
        var contracts = definitions.ToDictionary(input => input.Key, input => JsonSerializer.Serialize(input, JsonDefaults.Options), StringComparer.Ordinal);
        foreach (var definition in definitions)
        {
            if (!editorScriptInputContracts.TryGetValue(definition.Key, out var previous) || previous != contracts[definition.Key]) continue;
            if (!prepared.TryGetValue(definition.Key, out var value)) continue;
            preserved[definition.Key] = value;
        }
        var panel = definitions.Count == 0 ? null : new ScriptInputPanel(definitions, preserved);
        ScriptInputsHost.Children.Clear();
        if (panel is not null) ScriptInputsHost.Children.Add(panel);
        editorScriptInputs = panel;
        editorScriptInputsSignature = signature;
        editorScriptInputContracts = contracts;
    }

    private void InsertScriptInput_Click(object sender, RoutedEventArgs e)
    {
        if (editorBusy || editingControl is null || sender is not Button { Tag: string kind }) return;
        if (SelectedControlKind is not (ControlKind.Script or ControlKind.ScriptToggle)) ControlKindBox.SelectedItem = ControlKind.Script;
        var editor = ActiveScriptEditor;
        string source = ScriptEditor.Text + "\n" + ScriptOffEditor.Text;
        string name = kind == "text" ? "text" : kind == "slider" ? "range" : kind == "number" ? "amount" : kind == "toggle" ? "enabled" : kind == "choice" ? "mode" : "message";
        string baseName = name;
        for (int suffix = 2; Regex.IsMatch(source, @"\b" + Regex.Escape(name) + @"\b", RegexOptions.CultureInvariant); suffix++) name = baseName + suffix;
        string code = kind switch
        {
            "text" => $"var {name} = Inputs.Text(\"{name}\", \"\", label: \"Text\");",
            "number" => $"var {name} = Inputs.Number<int>(\"{name}\", 100, label: \"Amount\");",
            "slider" => $"var {name} = Inputs.Slider(\"{name}\", 15, 0, 100, 1, label: \"Range\");",
            "toggle" => $"var {name} = Inputs.Toggle(\"{name}\", true, label: \"Enabled\");",
            "choice" => $"var {name} = Inputs.Choice(\"{name}\", \"Normal\", new[] {{ \"Normal\", \"Fast\" }}, label: \"Mode\");",
            _ => $"var {name} = \"My module is working\";\nLog({name});"
        };
        var tree = CSharpSyntaxTree.ParseText(editor.Text, new CSharpParseOptions(kind: SourceCodeKind.Script));
        var root = tree.GetCompilationUnitRoot();
        int offset = root.Members.FirstOrDefault()?.SpanStart ?? editor.Text.Length;
        string prefix = offset > 0 && editor.Text[offset - 1] != '\n' ? "\n" : "";
        editor.Document.Insert(offset, prefix + code + "\n");
        editor.CaretOffset = offset + prefix.Length + code.Length;
        editor.ScrollToLine(editor.Document.GetLineByOffset(editor.CaretOffset).LineNumber);
        editor.Focus();
        RefreshEditorScriptInputs();
    }
}
