using System.IO;
using System.Windows;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void AdapterWorkspace_Click(object sender,RoutedEventArgs e)=>await Run(async()=>
    {
        if(!await PrepareProjectActionAsync())return;var profile=Clone(RequireProfile());
        var window=new AdapterWorkspaceWindow(profile,Path.Combine(store.Root,"adapters"),async adapter=>
        {
            if(selectedProfile?.Id!=profile.Id)throw new InvalidOperationException("The selected project changed.");
            var updated=Clone(RequireProfile());int index=updated.Adapters.FindIndex(item=>item.Id==adapter.Id);
            if(adapter.LaunchEnabled)foreach(var other in updated.Adapters)other.LaunchEnabled=false;
            if(index<0)updated.Adapters.Add(adapter);else updated.Adapters[index]=adapter;
            await CommitProfileAsync(updated);
        },async(adapter,request)=>
        {
            if(selectedProfile?.Id!=profile.Id||!ProfileAttached)throw new InvalidOperationException("Attach this project's game before reading the live adapter catalog.");
            var identity=session.MemoryState!.SessionId;var worker=session.RequireTrainer();
            var result=await worker.InvokeAsync<AdapterCallResult>("adapter.inspect",new AdapterInspectionRequest(adapter,RequireProfile().ExpectedSha256??"",request with{SessionId=identity}));
            if(session.MemoryState?.SessionId!=identity||!ReferenceEquals(worker,session.Trainer))throw new InvalidOperationException("The attachment changed during inspection.");
            return result;
        }){Owner=this};window.ShowDialog();
    });
}
