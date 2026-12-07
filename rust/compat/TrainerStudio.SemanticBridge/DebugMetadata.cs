using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using dnlib.DotNet;
using dnlib.DotNet.Pdb;

namespace TrainerStudio.SemanticBridge;

/// <summary>Metadata and symbol reader projection; Rust selects files and decides source and breakpoint policy.</summary>
internal static class DebugMetadata
{
    public static object Invoke(JsonElement request)
    {
        byte[] image = request.GetProperty("imageBase64").GetBytesFromBase64();
        byte[]? pdb = request.TryGetProperty("pdbBase64", out var supplied) && supplied.ValueKind == JsonValueKind.String ? supplied.GetBytesFromBase64() : null;
        using var module = ModuleDefMD.Load(image, new ModuleCreationOptions { TryToLoadPdbFromDisk = false, PdbOptions = PdbReaderOptions.None, PdbFileOrData = pdb });
        var points = new Dictionary<int, List<object>>(); var locals = new Dictionary<int, List<object>>(); string status = "No symbols";
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        bool portable = false;
        try
        {
            if (pe.TryOpenAssociatedPortablePdb(request.GetProperty("path").GetString()!, _ => pdb is null ? null : new MemoryStream(pdb, writable: false), out var provider, out _))
            {
                using (provider)
                {
                    var reader = provider!.GetMetadataReader();
                    foreach (var handle in reader.MethodDebugInformation)
                    {
                        int token = MetadataTokens.GetToken(handle.ToDefinitionHandle()); var info = reader.GetMethodDebugInformation(handle);
                        foreach (var point in info.GetSequencePoints())
                        {
                            var documentHandle = point.Document.IsNil ? info.Document : point.Document;
                            if (documentHandle.IsNil) continue;
                            var document = reader.GetDocument(documentHandle);
                            if (!points.TryGetValue(token, out var list)) points[token] = list = [];
                            list.Add(new { offset = point.Offset, hidden = point.IsHidden, line = point.StartLine, endLine = point.EndLine, path = reader.GetString(document.Name), algorithm = document.HashAlgorithm.IsNil ? "" : reader.GetGuid(document.HashAlgorithm).ToString(), checksum = Convert.ToHexString(reader.GetBlobBytes(document.Hash)) });
                        }
                    }
                    foreach (var scopeHandle in reader.LocalScopes)
                    {
                        var scope = reader.GetLocalScope(scopeHandle); int token = MetadataTokens.GetToken(scope.Method);
                        if (!locals.TryGetValue(token, out var list)) locals[token] = list = [];
                        foreach (var localHandle in scope.GetLocalVariables()) { var local = reader.GetLocalVariable(localHandle); list.Add(new { index = local.Index, name = reader.GetString(local.Name), start = scope.StartOffset, end = scope.EndOffset }); }
                    }
                    portable = true; status = "PortablePDB";
                }
            }
        }
        catch (BadImageFormatException) { points.Clear(); locals.Clear(); }
        if (!portable && module.PdbState is not null)
        {
            status = module.PdbState.PdbFileKind.ToString();
            foreach (var method in module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody))
            {
                int token = (int)method.MDToken.Raw;
                points[token] = method.Body.Instructions.Where(instruction => instruction.SequencePoint is not null).Select(instruction => { var point = instruction.SequencePoint!; return (object)new { offset = instruction.Offset, hidden = point.StartLine == 0xFEEFEE, line = point.StartLine, endLine = point.EndLine, path = point.Document.Url, algorithm = point.Document.CheckSumAlgorithmId.ToString(), checksum = Convert.ToHexString(point.Document.CheckSum) }; }).ToList();
                var names = new List<object>(); var scopes = new Stack<PdbScope>(); if (method.Body.PdbMethod?.Scope is { } root) scopes.Push(root);
                while (scopes.TryPop(out var scope)) { foreach (var local in scope.Variables) names.Add(new { index = local.Index, name = local.Name, start = scope.Start?.Offset ?? 0, end = scope.End?.Offset ?? uint.MaxValue }); foreach (var child in scope.Scopes) scopes.Push(child); }
                locals[token] = names;
            }
        }
        return new
        {
            status,
            methods = module.GetTypes().SelectMany(type => type.Methods).Select(method => new
            {
                token = method.MDToken.Raw, name = method.FullName, declaringType = method.DeclaringType.FullName.Replace('/', '+'), hasBody = method.HasBody, isStatic = method.IsStatic,
                parameters = method.Parameters.Select(parameter => parameter.IsHiddenThisParameter ? "this" : parameter.Name ?? "").ToArray(),
                localCount = method.Body?.Variables.Count ?? 0,
                instructions = method.Body?.Instructions.Select(instruction => instruction.Offset).ToArray() ?? [],
                endOffset = method.Body?.Instructions.LastOrDefault() is { } last ? last.Offset + last.GetSize() : 0,
                points = points.GetValueOrDefault((int)method.MDToken.Raw) ?? [], locals = locals.GetValueOrDefault((int)method.MDToken.Raw) ?? []
            }).ToArray(),
            types = module.GetTypes().Select(type => new { token = type.MDToken.Raw, name = type.FullName, fields = type.Fields.Select(field => new { token = field.MDToken.Raw, name = field.Name.String, isStatic = field.IsStatic, type = field.FieldType.FullName }).ToArray() }).ToArray()
        };
    }
}
