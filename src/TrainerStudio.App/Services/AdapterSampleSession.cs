using System.Diagnostics;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Owns only a newly launched SDK sample; it never reuses or attaches a user's game process.</summary>
public sealed class AdapterSampleSession : IAsyncDisposable
{
    private readonly Process process;
    private readonly long started;
    private int disposed;
    public Guid SessionId { get; } = Guid.NewGuid();
    public AdapterDefinition Adapter { get; }
    public int ProcessId=>process.Id;
    public bool IsAlive{get{if(Volatile.Read(ref disposed)!=0)return false;try{return !process.HasExited;}catch(InvalidOperationException)when(Volatile.Read(ref disposed)!=0){return false;}}}
    private AdapterSampleSession(Process process,AdapterDefinition adapter){this.process=process;Adapter=adapter;started=process.StartTime.ToUniversalTime().Ticks;}
    public static async Task<AdapterSampleSession> LaunchAsync(AdapterDefinition source,string executable,string assetRoot,
        Action<string>? log=null,CancellationToken cancellation=default)
    {
        var build=await AdapterBuildService.BuildAsync(source,executable,assetRoot,log,cancellation);
        var adapter=build.Adapter with{LaunchEnabled=true};
        var profile=new GameProfile{ExecutablePath=executable,LaunchExecutablePath=executable,ExpectedSha256=adapter.ExpectedTargetSha256,Adapters=[adapter]};
        var start=await AdapterLaunch.CreateStartInfoAsync(profile);start.CreateNoWindow=true;start.RedirectStandardOutput=true;start.RedirectStandardError=true;
        var process=new Process{StartInfo=start};
        process.OutputDataReceived+=(_,e)=>{if(e.Data is not null)log?.Invoke(e.Data);};
        process.ErrorDataReceived+=(_,e)=>{if(e.Data is not null)log?.Invoke(e.Data);};
        cancellation.ThrowIfCancellationRequested();
        if(!process.Start()){process.Dispose();throw new InvalidOperationException("The example game could not start.");}
        AdapterSampleSession? session=null;
        try
        {
            process.BeginOutputReadLine();process.BeginErrorReadLine();session=new AdapterSampleSession(process,adapter);
            DateTime deadline=DateTime.UtcNow.AddSeconds(15);
            while(true)
            {
                cancellation.ThrowIfCancellationRequested();
                if(process.HasExited)throw new InvalidOperationException("The example game exited before its adapter became ready.");
                try
                {
                    var ready=await session.CallAsync("$describe",cancellation:cancellation);
                    if(!ready.Success)throw new InvalidOperationException(ready.Message);return session;
                }
                catch(InvalidOperationException error) when(error.InnerException is TimeoutException&&DateTime.UtcNow<deadline)
                {await Task.Delay(100,cancellation);}
            }
        }
        catch{if(session is not null)await session.DisposeAsync();else await DisposeProcessAsync(process);throw;}
    }
    public Task<AdapterCallResult> CallAsync(string command,IReadOnlyDictionary<string,string>? arguments=null,CancellationToken cancellation=default)
    {
        if (!IsAlive) throw new InvalidOperationException("Launch the owned sample before running an adapter request.");
        return AdapterClient.ExecuteAsync(Adapter,process.Id,started,new(Adapter.Id,command,arguments),cancellation);
    }
    public async Task<AdapterCallResult> TestActionsAsync(CancellationToken cancellation=default)
    {
        // These are explicit, bounded sample-game mutations. Tests never run against the profile target.
        var before=await CallAsync("inspect",cancellation:cancellation);
        if(!before.Success)throw new InvalidOperationException(before.Message);
        var resource=await CallAsync("addMoney",new Dictionary<string,string>{{"amount","5"}},cancellation);
        if(!resource.Success)throw new InvalidOperationException(resource.Message);
        var spawned=await CallAsync("spawn",new Dictionary<string,string>{{"count","1"}},cancellation);
        if(!spawned.Success)throw new InvalidOperationException(spawned.Message);
        var moved=await CallAsync("teleport",new Dictionary<string,string>{{"entity","player"},{"x","1"},{"y","2"},{"z","3"}},cancellation);
        if(!moved.Success)throw new InvalidOperationException(moved.Message);
        var page=await CallAsync("$browse",new Dictionary<string,string>{{"collection","entities"},{"offset","0"},{"count","100"}},cancellation);
        if(!page.Success)throw new InvalidOperationException(page.Message);
        var after=await CallAsync("inspect",cancellation:cancellation);
        if(!after.Success)throw new InvalidOperationException(after.Message);
        return page with{Values=after.Values,Message="Inspected, added 5 resources, spawned one entity, moved the player, and read the sample back."};
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;await DisposeProcessAsync(process);
    }
    private static async Task DisposeProcessAsync(Process process)
    {
        try
        {
            try{if(!process.HasExited)process.Kill(entireProcessTree:true);}
            catch(InvalidOperationException)when(process.HasExited){}
            catch(System.ComponentModel.Win32Exception)when(process.HasExited){}
            await process.WaitForExitAsync();
        }
        finally{process.Dispose();}
    }
}
