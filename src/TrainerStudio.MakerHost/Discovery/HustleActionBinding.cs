using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.MakerHost;

public sealed partial class MakerRuntime
{
    private static NetworkMethodBinding HustleActionBinding(GameProfile profile, NetworkMethodRow row, string code, bool outbound)
    {
        const string clientFile = "YomiMakerClient.dll", sessionFile = "YomiSession.exe";
        const string update = "Update the HUSTLE project to the edition with the generated RPC bindings. Its selected YomiMakerClient.dll and YomiSession.exe are required.";
        var assets = ProjectFileStore.CreateContext(profile, selectedOnly: true);
        var client = ProjectFileStore.Find(assets, clientFile);
        var session = ProjectFileStore.Find(assets, sessionFile);
        if (client == null || session == null || !string.Equals(profile.LaunchExecutablePath, "project-file:" + sessionFile, StringComparison.OrdinalIgnoreCase))
            return new("stale", update);
        try
        {
            using var clientStream = OpenVerified(client);
            using var sessionStream = OpenVerified(session);
            int requiredVersion = row.Name == "send_action" ? 1 : 2;
            if (HustleActionProtocol(clientStream) < requiredVersion || HustleActionProtocol(sessionStream) < requiredVersion) return new("stale", update);
            clientStream.Position = 0;
            string method = outbound ? row.Name + "_to_opponent" : row.Name;
            string identifier = SyntaxFacts.GetKeywordKind(method) == SyntaxKind.None ? method : "@" + method;
            var arguments = MethodSignatureDetails.FromGodotSignature(row.Signature, row.Name).Parameters;
            if (arguments == null) return new("stale", "The stock RPC declaration does not provide an argument list.");
            string target = $"new global::YomiPractice.Maker.Network(Api, AssetPath(\"{sessionFile}\")).{identifier}";
            var metadata = MetadataReference.CreateFromStream(clientStream);
            var options = ScriptOptions.Default.AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(ITrainerScriptApi).Assembly).AddReferences(metadata);
            string values = string.Join(", ", Enumerable.Repeat("default", arguments.Count));
            var compilation = CSharpScript.Create($"await {target}({values});", options, typeof(ScriptCompletionGlobals)).GetCompilation();
            if (compilation.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return new("stale", update);
            var tree = compilation.SyntaxTrees.Single();
            var call = tree.GetRoot().DescendantNodes().OfType<AwaitExpressionSyntax>().Single().Expression;
            if (compilation.GetSemanticModel(tree).GetSymbolInfo(call).Symbol is not IMethodSymbol symbol ||
                !SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.GetAssemblyOrModuleSymbol(metadata)) ||
                symbol.ContainingType.ToDisplayString() != "YomiPractice.Maker.Network" || symbol.Name != method ||
                !symbol.Parameters.Select(p => p.Name).SequenceEqual(arguments.Select(a => a.Name))) return new("stale", update);
            var parameters = symbol.Parameters.Select((p, i) => new MethodParameterDetail(p.Name, p.Type.ToDisplayString(), null,
                arguments[i].DefaultValue, arguments[i].Optional)).ToArray();
            string? reference = ScriptAssetResolvers.HasActiveFileReference(code, assets, client) ? null : $"#r \"{clientFile}\"";
            return new("project", outbound ? "Dispatch this RPC to the opponent using the current game transport." :
                "Invoke the declared method on this game client.",
                Reference: reference, Signature: symbol.ToDisplayString(), Parameters: parameters,
                ReturnType: symbol.ReturnType.ToDisplayString(), CallTarget: target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidDataException)
        {
            return new("stale", update + " " + error.Message);
        }
    }

    private static int HustleActionProtocol(Stream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) return 0;
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly) return 0;
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection") || !metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;
            var blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() == 1 && blob.ReadSerializedString() == "YomiHustle.NetworkActions")
                return blob.ReadSerializedString() switch { "1" => 1, "2" => 2, _ => 0 };
        }
        return 0;
    }
}
