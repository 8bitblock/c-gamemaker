using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed record MakerFileImport(Guid ProjectId, string Path, string? RelativePath = null, bool BuilderOnly = false);
public sealed record MakerFileSelection(Guid ProjectId, Guid FileId, bool Included);

public sealed partial class MakerRuntime
{
    private readonly object portableBuildGate = new();
    private CancellationTokenSource? portableBuildCancellation;

    private async Task<object?> DispatchPortableAsync(RpcRequest request)
    {
        switch (request.Method)
        {
            case "maker.files.list":
                return (await ProjectAsync(request.Read<MakerProjectRequest>().ProjectId)).Files;
            case "maker.files.import":
            {
                var input = request.Read<MakerFileImport>();
                await ProjectAsync(input.ProjectId);
                var file = await ProjectFileStore.ImportAsync(input.Path, store.Root, input.ProjectId, input.RelativePath, input.BuilderOnly);
                return await EditProjectAsync(input.ProjectId, profile => GeneratedProjectFiles.Merge(profile, [file]));
            }
            case "maker.files.include":
            {
                var input = request.Read<MakerFileSelection>();
                return await EditProjectAsync(input.ProjectId, profile =>
                {
                    int index = profile.Files.FindIndex(file => file.Id == input.FileId);
                    if (index < 0) throw new ArgumentException("This file is no longer in the project. Reload its files.");
                    if (profile.Files[index].BuilderOnly && input.Included) throw new ArgumentException("Source and symbols are retained in the builder; they are not runtime files.");
                    profile.Files[index] = profile.Files[index] with { IncludeInNextBuild = input.Included };
                });
            }
            case "maker.build.cancel":
                lock (portableBuildGate) portableBuildCancellation?.Cancel();
                return new OperationResult(true, "Build cancellation requested.");
            case "maker.build.settings":
                return await PortableBuildSettingsStore.LoadAsync(store.Root);
            case "maker.build.saveSettings":
                var settings = request.Read<PortableBuildRequest>();
                return await PortableBuildSettingsStore.SaveAsync(store.Root, settings);
            case "maker.build.validate":
            case "maker.build.create":
            {
                var input = request.Read<PortableBuildRequest>();
                using var cancellation = new CancellationTokenSource();
                lock (portableBuildGate)
                {
                    if (portableBuildCancellation is not null) throw new InvalidOperationException("A build is already running.");
                    portableBuildCancellation = cancellation;
                }
                try
                {
                    // Capture immutable saved inputs before work starts; later Maker edits belong to the next build.
                    var document = await LibraryAsync(false);
                    var profiles = JsonSerializer.Deserialize<ProfileDocument>(JsonSerializer.Serialize(document, JsonDefaults.Options), JsonDefaults.Options)!.Profiles;
                    var service = new PortableBuildService(dataRoot: store.Root);
                    input = await PortableBuildSettingsStore.SaveAsync(store.Root, input);
                    if (request.Method == "maker.build.validate") return await service.ValidateAsync(input, profiles, cancellation.Token);
                    return await service.BuildAsync(input, profiles, progress => _ = emit("maker.build.progress", progress), cancellation.Token);
                }
                finally { lock (portableBuildGate) if (ReferenceEquals(portableBuildCancellation, cancellation)) portableBuildCancellation = null; }
            }
            default: throw new ArgumentException("Unknown build or project file action.");
        }
    }

    private async Task<GameProfile> RegisterGeneratedFilesAsync(Guid projectId, string directory)
    {
        var files = await GeneratedProjectFiles.ImportAsync(directory, store.Root, projectId);
        return await EditProjectAsync(projectId, profile => GeneratedProjectFiles.Merge(profile, files));
    }
}
