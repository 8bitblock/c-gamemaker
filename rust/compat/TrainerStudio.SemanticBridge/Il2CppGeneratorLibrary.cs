using System.Text.Json;
using AsmResolver.DotNet;
using AssetRipper.Primitives;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using LibCpp2IL;

namespace TrainerStudio.SemanticBridge;

/// <summary>Direct third-party parser/emitter calls. Rust supplies validated snapshots and each output path.</summary>
internal static class Il2CppGeneratorLibrary
{
    private static List<AssemblyDefinition>? assemblies;
    public static object? Invoke(string method, JsonElement parameters)
    {
        switch (method)
        {
            case "semantic.il2cpp.generate.references":
                byte[] binary = parameters.GetProperty("binaryBase64").GetBytesFromBase64();
                byte[] metadata = parameters.GetProperty("metadataBase64").GetBytesFromBase64();
                var version = UnityVersion.Parse(parameters.GetProperty("unityVersion").GetString()!);
                InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
                InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
                LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
                Cpp2IlApi.InitializeLibCpp2Il(binary, metadata, version, false);
                var layers = new List<Cpp2IlProcessingLayer> { new AttributeInjectorProcessingLayer() };
                foreach (var layer in layers) layer.PreProcess(Cpp2IlApi.CurrentAppContext, layers);
                foreach (var layer in layers) layer.Process(Cpp2IlApi.CurrentAppContext);
                assemblies = new AsmResolverDllOutputFormatDefault().BuildAssemblies(Cpp2IlApi.CurrentAppContext).ToList();
                LibCpp2IlMain.Reset(); Cpp2IlApi.CurrentAppContext = null!;
                return assemblies.Select(assembly => assembly.Name?.ToString()).ToArray();
            case "semantic.il2cpp.generate.write":
                (assemblies ?? throw new InvalidOperationException("No parsed IL2CPP assemblies."))[parameters.GetProperty("index").GetInt32()].Write(parameters.GetProperty("path").GetString()!);
                return null;
            case "semantic.il2cpp.generate.interop":
                try
                {
                    using var generator = Il2CppInteropGenerator.Create(new GeneratorOptions
                    {
                        Source = assemblies ?? throw new InvalidOperationException("No parsed IL2CPP assemblies."),
                        OutputDir = parameters.GetProperty("interopDirectory").GetString()!,
                        UnityBaseLibsDir = parameters.GetProperty("unityLibrariesDirectory").GetString()!,
                        GameAssemblyPath = parameters.GetProperty("binarySnapshotPath").GetString()!,
                        Parallel = false
                    }).AddInteropAssemblyGenerator();
                    generator.Run(); return null;
                }
                finally { assemblies = null; }
            default: throw new ArgumentException("Unknown IL2CPP library operation.");
        }
    }
}
