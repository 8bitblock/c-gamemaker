namespace TrainerStudio.Core;

public sealed record Il2CppBindingRequest(string ExecutablePath, string BinaryPath, string MetadataPath, string UnityVersion,
    string UnityLibrariesDirectory, string OutputDirectory, IReadOnlyList<RuntimeModuleIdentity> Modules);
public sealed record Il2CppBindingResponse(bool Success, string? Error = null,
    string InteropDirectory = "", string SourceDirectory = "", IReadOnlyList<string>? Notes = null);
