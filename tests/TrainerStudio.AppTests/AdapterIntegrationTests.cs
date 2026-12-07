using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class AdapterIntegrationTests
{
    [Theory]
    [InlineData(AdapterRuntime.CoreClr)]
    [InlineData(AdapterRuntime.Native)]
    public async Task Built_adapter_launches_describes_browses_and_executes_on_owned_game(AdapterRuntime runtime)
    {
        string directory=Path.Combine(Path.GetTempPath(),"TrainerStudio-Adapter-Test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);Process? process=null;
        var log=new StringBuilder();
        try
        {
            var definition=AdapterBuildService.Starter(runtime);
            definition.Commands.Single(command=>command.Id=="inspect").Arguments=[
                new(){Key="narrow",Label="Narrow integer",Kind=AdapterArgumentKind.Integer,NumericType=ValueKind.UInt8,DefaultValue="0"},
                new(){Key="single",Label="Single precision",Kind=AdapterArgumentKind.Number,NumericType=ValueKind.Float32,DefaultValue="0"},
                new(){Key="wide",Label="Unsigned 64 bit",Kind=AdapterArgumentKind.Integer,NumericType=ValueKind.UInt64,DefaultValue="0"}];
            string game=await AdapterSampleBuilder.BuildAsync(definition,Path.Combine(directory,"sample"),null,line=>{lock(log)log.AppendLine(line);},CancellationToken.None);
            var built=await AdapterBuildService.BuildAsync(definition,game,Path.Combine(directory,"adapters"),line=>{lock(log)log.AppendLine(line);});
            var adapter=built.Adapter with{LaunchEnabled=true};
            var profile=new GameProfile{ExecutablePath=game,LaunchExecutablePath=game,ExpectedSha256=await BuildFingerprint.ComputeAsync(game),Adapters=[adapter]};
            var start=await AdapterLaunch.CreateStartInfoAsync(profile);start.RedirectStandardOutput=true;start.RedirectStandardError=true;start.CreateNoWindow=true;
            string pauseFile=Path.Combine(directory,"pause-game");start.Environment["TRAINERSTUDIO_FIXTURE_PAUSE_FILE"]=pauseFile;
            process=Process.Start(start)!;
            string? ready=await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(ready=="READY","Game did not start: "+ready+"\n"+(process.HasExited?await process.StandardError.ReadToEndAsync():"")+log);
            long started=process.StartTime.ToUniversalTime().Ticks;
            Task<AdapterCallResult> Call(string command,Dictionary<string,string>? arguments=null)=>AdapterClient.ExecuteAsync(adapter,process.Id,started,new(adapter.Id,command,arguments));
            var numeric=new AdapterWireRequest(1,Guid.NewGuid(),adapter.Id,process.Id,started,DateTime.UtcNow.AddSeconds(7).Ticks,"inspect",new Dictionary<string,string>{{"narrow","255"},{"single","1"},{"wide","18446744073709551615"}});
            Assert.True((await Wire(adapter,process,started,numeric)).Result.Success);
            // The wire limit counts UTF-8 JSON bytes. Both SDKs must accept the final delimiter separately.
            Assert.True((await Wire(adapter,process,started,numeric with { RequestId = Guid.NewGuid() }, padToLimit: true)).Result.Success);
            foreach(var values in new[]{new Dictionary<string,string>(numeric.Arguments){["narrow"]="256"},new Dictionary<string,string>(numeric.Arguments){["single"]="1e39"}})
                Assert.False((await Wire(adapter,process,started,numeric with{RequestId=Guid.NewGuid(),Arguments=values})).Result.Success);
            var description=await Call("$describe");Assert.True(description.Success,description.Message);Assert.Equal(4,description.Commands!.Count);Assert.Single(description.Collections!);
            foreach (byte[] rejected in new[] { new byte[65537], Encoding.UTF8.GetBytes(JsonSerializer.Serialize(numeric with { RequestId = Guid.NewGuid() }, JsonDefaults.Options) + "\n{}\n") })
            {
                using var invalid = new NamedPipeClientStream(".", AdapterClient.PipeName(adapter.Id, process.Id, started), PipeDirection.InOut, PipeOptions.Asynchronous);
                await invalid.ConnectAsync(3000);
                await invalid.WriteAsync(rejected);
                Assert.Equal(0, await invalid.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(4)));
            }
            var before=await Call("$browse",new(){{"collection","entities"},{"offset","0"},{"count","10"}});Assert.Single(before.Entities!);
            var spawn=await Call("spawn",new(){{"count","3"}});Assert.True(spawn.Success,spawn.Message);Assert.Equal("4",spawn.Values["entityCount"]);
            var moved=await Call("teleport",new(){{"entity","player"},{"x","12.5"},{"y","-2"},{"z","8"}});Assert.True(moved.Success,moved.Message);
            var page=await Call("$browse",new(){{"collection","entities"},{"offset","0"},{"count","2"}});Assert.Equal(2,page.Entities!.Count);Assert.True(page.HasMore);Assert.Equal(12.5,double.Parse(page.Entities[0].Values["x"],System.Globalization.CultureInfo.InvariantCulture));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>Call("spawn",new(){{"count","21"}}));
            var money=await Call("addMoney",new(){{"amount","7"}});Assert.Equal("107",money.Values["money"]);
            // Send the identical wire request twice: server deduplication must prevent a second mutation.
            var command=new AdapterWireRequest(1,Guid.NewGuid(),adapter.Id,process.Id,started,DateTime.UtcNow.AddSeconds(7).Ticks,"addMoney",new Dictionary<string,string>{{"amount","5"}});
            var first=await Wire(adapter,process,started,command);var duplicate=await Wire(adapter,process,started,command);
            Assert.Equal("112",first.Result.Values["money"]);Assert.Equal(first.Result.Values["money"],duplicate.Result.Values["money"]);
            var current=await Call("inspect");Assert.Equal("112",current.Values["money"]);
            var expired=await Wire(adapter,process,started,command with{RequestId=Guid.NewGuid(),DeadlineUtcTicks=DateTime.UtcNow.AddSeconds(-1).Ticks});Assert.False(expired.Result.Success);
            Assert.Equal("112",(await Call("inspect")).Values["money"]);
            await File.WriteAllTextAsync(pauseFile,"pause");await Task.Delay(50);
            var queued=await Wire(adapter,process,started,command with{RequestId=Guid.NewGuid(),DeadlineUtcTicks=DateTime.UtcNow.AddMilliseconds(250).Ticks});Assert.False(queued.Result.Success);
            File.Delete(pauseFile);await Task.Delay(100);Assert.Equal("112",(await Call("inspect")).Values["money"]);
            await File.WriteAllTextAsync(pauseFile,"pause");await Task.Delay(50);
            using(var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>AdapterClient.ExecuteAsync(adapter,process.Id,started,new(adapter.Id,"addMoney",new Dictionary<string,string>{{"amount","9"}}),cancel.Token));
            File.Delete(pauseFile);await Task.Delay(100);Assert.Equal("112",(await Call("inspect")).Values["money"]);

            await using var worker=new RpcClient(TestTarget.FindBuilt("src","TrainerStudio.TrainerWorker",".exe"));
            await worker.InvokeAsync<MemoryStatus>("memory.attach",new AttachRequest(process.Id,started));
            string script=$$"""Log(Api.CallGameAction(new AdapterCallRequest(new Guid("{{adapter.Id}}"),"addMoney",new System.Collections.Generic.Dictionary<string,string> { ["amount"]="11" })).Message);""";
            async Task<ScriptStatus> Run(string? fingerprint)
            {
                Guid run=Guid.NewGuid();await worker.InvokeAsync<OperationResult>("script.run",new ScriptRunRequest(script,RunId:run,Adapters:[adapter],TargetSha256:fingerprint));
                for(int attempt=0;attempt<400;attempt++){var state=await worker.InvokeAsync<ScriptStatus>("script.status");if(state.RunId==run&&!state.Running)return state;await Task.Delay(40);}
                throw new TimeoutException("Adapter script did not finish.");
            }
            var executed=await Run(profile.ExpectedSha256);Assert.True(executed.State=="completed",executed.Error);Assert.Equal("123",(await Call("inspect")).Values["money"]);
            await worker.InvokeAsync<OperationResult>("session.pauseWrites",new PauseWritesRequest(true));
            var blocked=await Run(profile.ExpectedSha256);Assert.Equal("failed",blocked.State);Assert.Contains("paused",blocked.Error,StringComparison.OrdinalIgnoreCase);Assert.Equal("123",(await Call("inspect")).Values["money"]);
            await worker.InvokeAsync<OperationResult>("session.pauseWrites",new PauseWritesRequest(false));
            var mismatch=await Run(new string('A',64));Assert.Equal("failed",mismatch.State);Assert.Contains("exact accepted",mismatch.Error,StringComparison.OrdinalIgnoreCase);Assert.Equal("123",(await Call("inspect")).Values["money"]);
            await worker.InvokeAsync<OperationResult>("memory.detach");
            // The workspace's explicit sample workflow owns a separate process and keeps the original target unchanged.
            await using(var owned=await AdapterSampleSession.LaunchAsync(definition,game,Path.Combine(directory,"sample-action-assets"),line=>{lock(log)log.AppendLine(line);}))
            {
                Assert.NotEqual(process.Id,owned.ProcessId);
                var tested=await owned.TestActionsAsync();Assert.Equal(2,tested.Entities!.Count);
                Assert.Equal("105",tested.Values["money"]);
                Assert.Equal(1,double.Parse(tested.Entities[0].Values["x"],System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal("123",(await Call("inspect")).Values["money"]);
                await owned.DisposeAsync();await owned.DisposeAsync();Assert.False(owned.IsAlive);
            }
        }
        catch(Exception ex){throw new Exception(ex.Message+"\nBuild output:\n"+log,ex);}
        finally
        {
            if(process is not null){if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}process.Dispose();}
            if(directory.StartsWith(Path.GetTempPath(),StringComparison.OrdinalIgnoreCase))Directory.Delete(directory,true);
        }
    }
    private static async Task<AdapterWireResponse> Wire(AdapterDefinition adapter,Process process,long started,AdapterWireRequest request, bool padToLimit = false)
    {
        using var pipe=new NamedPipeClientStream(".",AdapterClient.PipeName(adapter.Id,process.Id,started),PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(3000);using var reader=new StreamReader(pipe,Encoding.UTF8,false,4096,true);
        string json = JsonSerializer.Serialize(request,JsonDefaults.Options);
        if (padToLimit) json += new string(' ', 65536 - Encoding.UTF8.GetByteCount(json));
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(json+"\n"));
        return JsonSerializer.Deserialize<AdapterWireResponse>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!,JsonDefaults.Options)!;
    }
}
