using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using Microsoft.Win32;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

/// <summary>A focused adapter source/build workspace; it never runs code as part of saving or compilation.</summary>
public sealed partial class AdapterWorkspaceWindow : Window
{
    private readonly GameProfile profile;
    private readonly string root;
    private readonly Func<AdapterDefinition,Task> save;
    private readonly Func<AdapterDefinition,AdapterCallRequest,Task<AdapterCallResult>> inspect;
    private readonly ObservableCollection<AdapterDefinition> adapters;
    private readonly ComboBox selection=new(){Width=250,DisplayMemberPath=nameof(AdapterDefinition.Name)};
    private readonly TextBox name=new(){Width=240};
    private readonly CheckBox launch=new(){Content="Load on next launch",Margin=new Thickness(12,8,8,8)};
    private readonly ListBox files=new(){DisplayMemberPath=nameof(AdapterSourceFile.Name)};
    private readonly TextEditor editor=new(){ShowLineNumbers=true,FontFamily=new FontFamily("Consolas"),FontSize=13,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly TextEditor commands=new(){ShowLineNumbers=true,FontFamily=new FontFamily("Consolas"),FontSize=12};
    private readonly TextBox output=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,FontFamily=new FontFamily("Consolas"),FontSize=12};
    private readonly TextBox collection=new(){Text="entities",Width=160};
    private readonly ListBox entities=new();
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)};
    private readonly Grid workspace=new();
    private AdapterDefinition? current;
    private AdapterSourceFile? openFile;
    private string baseline="";
    private bool loading,busy,closingApproved;
    private CancellationTokenSource? build;
    private AdapterSampleSession? sample;
    private string? sampleExecutable,sampleDirectory;
    private AdapterRuntime? sampleRuntime;
    private Guid? builtSampleAdapter;
    private readonly ComboBox browseTarget=new(){ItemsSource=new[]{"Attached project","Owned sample"},SelectedIndex=0,Width=150};
    private readonly TextBlock browsePage=new(){Text="Page 1",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8)};
    private int browseOffset;
    private long browseRevision;
    private bool browseHasMore;
    private Button? launchSampleButton,testSampleButton,stopSampleButton;
    public AdapterWorkspaceWindow(GameProfile profile,string root,Func<AdapterDefinition,Task> save,Func<AdapterDefinition,AdapterCallRequest,Task<AdapterCallResult>> inspect)
    {
        this.profile=profile;this.root=root;this.save=save;this.inspect=inspect;
        adapters=new(profile.Adapters.Select(Clone));Title="Adapter workspace";Width=1160;Height=830;MinWidth=850;MinHeight=640;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"BackgroundBrush");SetResourceReference(ForegroundProperty,"TextBrush");
        editor.SetResourceReference(BackgroundProperty,"InputBrush");editor.SetResourceReference(ForegroundProperty,"TextBrush");commands.SetResourceReference(BackgroundProperty,"InputBrush");commands.SetResourceReference(ForegroundProperty,"TextBrush");
        workspace.Margin=new Thickness(24);Content=workspace;
        foreach(var height in new[]{GridLength.Auto,GridLength.Auto,new GridLength(1,GridUnitType.Star),GridLength.Auto,new GridLength(140),GridLength.Auto})workspace.RowDefinitions.Add(new(){Height=height});
        var heading=new StackPanel();heading.Children.Add(new TextBlock{Text="Build game adapters",FontSize=25,FontWeight=FontWeights.SemiBold});
        heading.Children.Add(new TextBlock{Text="Create named game actions and entity browsers in C# or C++. The included starters use cooperative test games; retail games need their own dispatcher and plugin integration.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,14)});workspace.Children.Add(heading);
        var top=new WrapPanel();Grid.SetRow(top,1);workspace.Children.Add(top);selection.ItemsSource=adapters;top.Children.Add(selection);top.Children.Add(name);top.Children.Add(launch);
        foreach(var runtime in Enum.GetValues<AdapterRuntime>())top.Children.Add(Button(runtime switch { AdapterRuntime.CoreClr => "New .NET", AdapterRuntime.Native => "New C++", _ => "New Unity IL2CPP" },()=>NewAsync(runtime)));
        var tabs=new TabControl();Grid.SetRow(tabs,2);workspace.Children.Add(tabs);
        var source=new Grid();source.ColumnDefinitions.Add(new(){Width=new GridLength(270)});source.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});source.Children.Add(CreateSourcePanel());Grid.SetColumn(editor,1);source.Children.Add(editor);
        tabs.Items.Add(new TabItem{Header="Source",Content=source});tabs.Items.Add(new TabItem{Header="Command catalog",Content=CreateCommandCatalog()});
        var browser=new DockPanel();var browseButtons=new WrapPanel();DockPanel.SetDock(browseButtons,Dock.Top);browser.Children.Add(browseButtons);
        browseButtons.Children.Add(browseTarget);browseButtons.Children.Add(Button("Describe connected adapter",async()=>await InspectAsync("$describe")));browseButtons.Children.Add(collection);browseButtons.Children.Add(Button("Browse entities",async()=>{browseOffset=0;await InspectAsync("$browse");}));
        browseButtons.Children.Add(Button("Previous",async()=>{if(browseOffset>0){browseOffset=Math.Max(0,browseOffset-25);await InspectAsync("$browse");}}));
        browseButtons.Children.Add(Button("Next",async()=>{if(browseHasMore){browseOffset+=25;await InspectAsync("$browse");}}));browseButtons.Children.Add(browsePage);
        collection.TextChanged+=(_,_)=>ResetBrowse();browseTarget.SelectionChanged+=(_,_)=>ResetBrowse();
        browser.Children.Add(entities);tabs.Items.Add(new TabItem{Header="Live catalog / entities",Content=browser});
        tabs.Items.Add(new TabItem{Header="Test sample command",Content=CreateSampleCommandPanel()});
        var actions=new WrapPanel{Margin=new Thickness(0,12,0,0)};Grid.SetRow(actions,3);workspace.Children.Add(actions);
        actions.Children.Add(Button("Save adapter",SaveAsync));actions.Children.Add(Button("Build adapter",BuildAsync));
        var cancel=new Button{Content="Cancel build"};cancel.Click+=(_,_)=>build?.Cancel();actions.Children.Add(cancel);
        actions.Children.Add(Button("Export SDK project",ExportAsync));actions.Children.Add(Button("Build example game",BuildExampleAsync));
        launchSampleButton=Button("Launch sample",LaunchSampleAsync);testSampleButton=Button("Test sample actions",TestSampleAsync);stopSampleButton=Button("Stop sample",StopSampleAsync);
        launchSampleButton.IsEnabled=testSampleButton.IsEnabled=stopSampleButton.IsEnabled=false;actions.Children.Add(launchSampleButton);actions.Children.Add(testSampleButton);actions.Children.Add(stopSampleButton);
        Grid.SetRow(output,4);workspace.Children.Add(output);Grid.SetRow(status,5);workspace.Children.Add(status);
        selection.SelectionChanged+=async(_,_)=>{if(loading)return;var next=selection.SelectedItem as AdapterDefinition;if(next==current)return;if(busy||!await ConfirmAsync()){loading=true;selection.SelectedItem=current;loading=false;return;}loading=true;selection.SelectedItem=next;loading=false;Load(next);};
        files.SelectionChanged+=(_,_)=>{if(loading)return;CaptureFile();var selected=files.SelectedItem as AdapterSourceFile;Open(current?.Sources.FirstOrDefault(file=>file.Name==selected?.Name));SelectSourceTreeFile(selected?.Name);};
        output.MouseDoubleClick+=(_,_)=>
        {
            string line=output.GetLineText(output.GetLineIndexFromCharacterIndex(output.CaretIndex));
            var match=System.Text.RegularExpressions.Regex.Match(line,@"^(?:Error|Warning): (.+?): .* \((\d+),(\d+)\)$");
            if(!match.Success)match=System.Text.RegularExpressions.Regex.Match(line,@"^(.+?)\((\d+),(\d+)\):");
            if(!match.Success||current is null)return;
            var file=current.Sources.FirstOrDefault(file=>file.Name==match.Groups[1].Value||Path.GetFileName(file.Name)==Path.GetFileName(match.Groups[1].Value));
            if(file is null)return;files.SelectedItem=files.Items.Cast<AdapterSourceFile>().FirstOrDefault(item=>item.Name==file.Name);tabs.SelectedIndex=0;
            int row=Math.Clamp(int.Parse(match.Groups[2].Value),1,editor.Document.LineCount),column=Math.Max(1,int.Parse(match.Groups[3].Value));
            editor.ScrollTo(row,column);editor.TextArea.Caret.Line=row;editor.TextArea.Caret.Column=column;editor.Focus();
        };
        Closing+=async(_,e)=>{if(closingApproved)return;e.Cancel=true;if(busy){status.Text="Cancel the build before closing.";return;}try{if(await ConfirmAsync()){await StopSampleAsync();closingApproved=true;Close();}}catch(Exception error){status.Text="The sample could not be closed: "+error.GetBaseException().Message;Append(status.Text);}};
        if(adapters.Count>0){selection.SelectedIndex=0;Load(adapters[0]);}else status.Text="Choose New .NET, New C++, or New Unity IL2CPP to start. No target code is loaded into Maker.";
    }
    private Button Button(string label,Func<Task> action)
    {
        var button=new Button{Content=label};button.Click+=async(_,_)=>{if(busy)return;try{await action();}catch(Exception ex){status.Text=ex.GetBaseException().Message;Append(status.Text);}};return button;
    }
    private static AdapterDefinition Clone(AdapterDefinition value)=>JsonSerializer.Deserialize<AdapterDefinition>(JsonSerializer.Serialize(value,JsonDefaults.Options),JsonDefaults.Options)!;
    private void Append(string text)=>Dispatcher.Invoke(()=>{output.AppendText(text+Environment.NewLine);output.ScrollToEnd();});
    private void CaptureFile(){if(current is null||openFile is null)return;int index=current.Sources.FindIndex(file=>file.Name==openFile.Name);if(index>=0)current.Sources[index]=openFile with{Content=editor.Text};}
    private void Open(AdapterSourceFile? file){openFile=file;editor.Text=file?.Content??"";editor.SyntaxHighlighting=file?.Name.EndsWith(".cs")==true?HighlightingManager.Instance.GetDefinition("C#"):null;}
    private void Load(AdapterDefinition? value)
    {
        if(current?.Id!=value?.Id) ResetBrowse();
        loading=true;current=value;name.Text=value?.Name??"";launch.IsChecked=value?.LaunchEnabled??false;
        commands.Text=JsonSerializer.Serialize(value?.Commands??[],new JsonSerializerOptions(JsonDefaults.Options){WriteIndented=true});files.ItemsSource=value?.Sources;
        files.SelectedIndex=value?.Sources.Count>0?0:-1;Open(files.SelectedItem as AdapterSourceFile);RefreshSourceTree();LoadManifestFromJson();baseline=RawSignature();loading=false;
        BindSampleCommands();
        launchSampleButton!.IsEnabled = builtSampleAdapter is not null && builtSampleAdapter == value?.Id;
        testSampleButton!.IsEnabled = commandSession is not null;
        stopSampleButton!.IsEnabled = commandSession is not null;
        status.Text=value is null?"Choose an adapter.":$"{value.Runtime} · {value.Commands.Count} declared commands. Build before launch. Unity IL2CPP samples require a configured licensed Unity Editor.";
    }
    private string RawSignature()=>JsonSerializer.Serialize(new{name=name.Text,launch=launch.IsChecked,commands=commands.Text,sources=current?.Sources.Select(file=>new {file.Name,Content=file.Name==openFile?.Name?editor.Text:file.Content})});
    private AdapterDefinition Capture()
    {
        if(current is null)throw new InvalidOperationException("Create or select an adapter first.");CaptureFile();var value=Clone(current);value.Name=name.Text;value.LaunchEnabled=launch.IsChecked==true;
        value.Commands=JsonSerializer.Deserialize<List<AdapterCommandDefinition>>(commands.Text,JsonDefaults.Options)??throw new ArgumentException("A command list is required.");AdapterValidation.Validate(value);return value;
    }
    private async Task<bool> ConfirmAsync()
    {
        if(current is null||RawSignature()==baseline)return true;
        var answer=MessageBox.Show(this,"Save your adapter source and command catalog before leaving?","Unsaved adapter",MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
        if(answer==MessageBoxResult.Cancel)return false;if(answer==MessageBoxResult.Yes){try{await SaveAsync();}catch(Exception ex){status.Text=ex.Message;return false;}}return true;
    }
    private async Task NewAsync(AdapterRuntime runtime){if(!await ConfirmAsync())return;var value=AdapterBuildService.Starter(runtime);adapters.Add(value);loading=true;selection.SelectedItem=value;loading=false;Load(value);baseline="";}
    private async Task SaveAsync()
    {
        var value=Capture();SetAdapterBusy(true);
        try{await save(value);int index=adapters.IndexOf(current!);if(index>=0)adapters[index]=value;loading=true;selection.SelectedItem=value;loading=false;Load(value);status.Text="Adapter saved. Build and launch are separate explicit actions.";}
        finally{SetAdapterBusy(false);}
    }
    private async Task BuildAsync()
    {
        var value=Capture();SetAdapterBusy(true);build=new();
        try
        {
            if(!string.Equals(profile.ExpectedSha256,await BuildFingerprint.ComputeAsync(profile.ExecutablePath),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Accept the current game build in the project before binding an adapter.");
            output.Clear();var result=await AdapterBuildService.BuildAsync(value,profile.ExecutablePath,root,Append,build.Token);
            await save(result.Adapter);int index=adapters.IndexOf(current!);if(index>=0)adapters[index]=result.Adapter;loading=true;selection.SelectedItem=result.Adapter;loading=false;Load(result.Adapter);status.Text="Built and saved. Enable Load on next launch, save, then launch the compatible game.";
        }
        finally{SetAdapterBusy(false);build.Dispose();build=null;}
    }
    private async Task ExportAsync(){var value=Capture();var picker=new OpenFolderDialog{Title="Choose a parent folder for a new SDK project"};if(picker.ShowDialog(this)!=true)return;string folder=Path.Combine(picker.FolderName,"adapter-"+value.Id.ToString("N")[..8]+"-"+Guid.NewGuid().ToString("N")[..6]);await AdapterBuildService.ExportSourcesAsync(value,folder);status.Text="Exported SDK source: "+folder;}
    private void ResetBrowse()
    {
        browseRevision++; browseOffset=0; browseHasMore=false; browsePage.Text="Page 1";
        entities.ItemsSource=null; sampleEntityIds.Clear();
    }
    private async Task InspectAsync(string command)
    {
        long revision=++browseRevision;
        var arguments=command=="$browse"?new Dictionary<string,string>{{"collection",collection.Text},{"offset",browseOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)},{"count","25"}}:null;
        AdapterCallResult result;
        var inspectedSample = browseTarget.SelectedIndex == 1 ? sample : null;
        var inspectedAdapter = current?.Id;
        if(browseTarget.SelectedIndex==1)
        {
            if(inspectedSample?.IsAlive != true || inspectedSample.Adapter.Id != inspectedAdapter)throw new InvalidOperationException("Launch this adapter's owned sample before inspecting it.");
            result=await inspectedSample.CallAsync(command,arguments);
        }
        else{var value=Capture();AdapterAssetStore.Verify(value);result=await inspect(value,new(value.Id,command,arguments));}
        if (revision != browseRevision || current?.Id != inspectedAdapter || inspectedSample != (browseTarget.SelectedIndex == 1 ? sample : null)) return;
        if(!result.Success)throw new InvalidOperationException(result.Message);
        if(result.Collections?.FirstOrDefault() is {} first) collection.Text=first.Id;
        if (inspectedSample is not null && command == "$browse")
        {
            sampleEntityIds.Clear();
            foreach (var id in (result.Entities ?? []).Select(entity => entity.Id).Distinct()) sampleEntityIds.Add(id);
        }
        entities.ItemsSource=command=="$browse"?(result.Entities??[]).Select(entity=>$"{entity.Name} [{entity.Id}] — "+string.Join(", ",entity.Values.Select(pair=>$"{pair.Key}: {pair.Value}"))).ToArray():
            (result.Commands??[]).Select(item=>$"Action: {item.Name} ({item.Id})").Concat((result.Collections??[]).Select(item=>$"Collection: {item.Name} ({item.Id})")).ToArray();
        browseHasMore=result.HasMore;browsePage.Text=$"Page {browseOffset/25+1}";status.Text=result.Message+(result.HasMore?" · More entities available.":"");
    }
    private async Task BuildExampleAsync()
    {
        var value=Capture();var picker=new OpenFolderDialog{Title="Choose a parent folder for a new example game"};if(picker.ShowDialog(this)!=true)return;
        string? unity=null;if(value.Runtime==AdapterRuntime.UnityIl2Cpp){var editorPicker=new OpenFileDialog{Title="Select the licensed Unity Editor executable",Filter="Unity Editor|Unity.exe"};if(editorPicker.ShowDialog(this)!=true)return;unity=editorPicker.FileName;}
        string destination=Path.Combine(picker.FolderName,"adapter-example-"+Guid.NewGuid().ToString("N")[..8]);SetAdapterBusy(true);build=new();output.Clear();
        try{await StopSampleAsync();builtSampleAdapter=null;launchSampleButton!.IsEnabled=false;sampleExecutable=await AdapterSampleBuilder.BuildAsync(value,destination,unity,Append,build.Token);sampleRuntime=value.Runtime;sampleDirectory=destination;builtSampleAdapter=value.Id;launchSampleButton.IsEnabled=true;status.Text="Example built: "+sampleExecutable+". Launch sample builds a matching adapter and starts only this example.";}
        finally{SetAdapterBusy(false);build.Dispose();build=null;}
    }
    private async Task LaunchSampleAsync()
    {
        var value=Capture();if(sampleExecutable is null||sampleDirectory is null||sampleRuntime!=value.Runtime||builtSampleAdapter!=value.Id)throw new InvalidOperationException("Build an example game for this adapter first.");
        SetAdapterBusy(true);build=new();try{await StopSampleAsync();sample=await AdapterSampleSession.LaunchAsync(value,sampleExecutable,Path.Combine(sampleDirectory,"sample-adapters"),Append,build.Token);BindSampleCommands();browseTarget.SelectedIndex=1;testSampleButton!.IsEnabled=stopSampleButton!.IsEnabled=true;status.Text=$"Owned sample ready (PID {sample.ProcessId}). Open Test sample command to run a command from this build.";}
        finally{SetAdapterBusy(false);build.Dispose();build=null;}
    }
    private async Task TestSampleAsync()
    {
        if(sample is null||!sample.IsAlive||sample.Adapter.Id!=current?.Id)throw new InvalidOperationException("Launch this adapter's owned sample first.");
        SetAdapterBusy(true);build=new();try{var result=await sample.TestActionsAsync(build.Token);browseTarget.SelectedIndex=1;entities.ItemsSource=(result.Entities??[]).Select(entity=>$"{entity.Name} [{entity.Id}] — "+string.Join(", ",entity.Values.Select(pair=>$"{pair.Key}: {pair.Value}"))).ToArray();status.Text="Sample actions completed: added 5 resources, spawned one entity, moved its player, and read the result back.";}
        finally{SetAdapterBusy(false);build.Dispose();build=null;}
    }
    private async Task StopSampleAsync()
    {
        var previous=sample;sample=null;BindSampleCommands();if(browseTarget.SelectedIndex==1)ResetBrowse();if(previous is not null)await previous.DisposeAsync();if(testSampleButton is not null)testSampleButton.IsEnabled=false;if(stopSampleButton is not null)stopSampleButton.IsEnabled=false;
    }
    private void SetAdapterBusy(bool value)
    {
        busy=value;selection.IsEnabled=editor.IsEnabled=commands.IsEnabled=name.IsEnabled=launch.IsEnabled=!value;
        SetSourceAndCatalogEnabled(!value);
    }
}
