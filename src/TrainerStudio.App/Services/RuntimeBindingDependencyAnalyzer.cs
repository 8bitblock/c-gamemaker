using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.App.Services;

/// <summary>
/// Records reachable generated helper members without loading or executing helper/game code.
/// Unknown calls deliberately retain the ordinary accepted-build requirement.
/// </summary>
public static class RuntimeBindingDependencyAnalyzer
{
    public static Task PrepareAsync(GameProfile profile, CancellationToken cancellation = default, Action<string>? unsupported = null) => Task.Run(() =>
    {
        var assets = ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true);
        var images = new List<HelperImage>();
        try
        {
            foreach (var file in assets.Files.Where(file => file.RelativePath.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase)))
            {
                cancellation.ThrowIfCancellationRequested();
                ProjectFileStore.Verify(file);
                var catalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(File.ReadAllText(file.StoredPath), JsonDefaults.Options)
                    ?? throw new InvalidDataException("A helper binding catalog is empty.");
                HelperRuntimeValidation.Validate(catalog);
                // Terraria's .NET Framework helpers are refreshed from the same ECMA-335 metadata as Unity Mono's.
                if (catalog.Runtime is not (HelperRuntimeKind.UnityMono or HelperRuntimeKind.UnityIl2Cpp or HelperRuntimeKind.ClrFramework)) continue;
                string dllName = file.RelativePath[..^".runtime.json".Length] + ".dll";
                var dll = assets.Files.SingleOrDefault(candidate => candidate.RelativePath.Equals(dllName, StringComparison.OrdinalIgnoreCase));
                if (dll is null) continue;
                ProjectFileStore.Verify(dll);
                images.Add(new HelperImage(dll.StoredPath, catalog));
            }
            var options = ScriptAssetResolvers.Apply(ScriptOptions.Default
                .AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(AddressRecipe).Assembly)
                .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"), assets);
            foreach (var control in profile.Controls)
            {
                cancellation.ThrowIfCancellationRequested();
                control.RuntimeRebinding = null;
                if (images.Count == 0 || control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) continue;
                try
                {
                    var analysis = new Analysis(images, cancellation);
                    analysis.Script(CSharpScript.Create(control.Script, options, typeof(ScriptCompletionGlobals)).GetCompilation());
                    if (control.Kind == ControlKind.ScriptToggle)
                        analysis.Script(CSharpScript.Create(control.DisableScript, options, typeof(ScriptCompletionGlobals)).GetCompilation());
                    var dependencies = analysis.Dependencies();
                    if (dependencies.Count != 0) control.RuntimeRebinding = RuntimeRebindingCompatibility.Create(control, dependencies, assets);
                }
                catch (IncompleteAnalysisException error) { unsupported?.Invoke(control.Name + ": " + error); }
            }
        }
        finally { foreach (var image in images) image.Dispose(); }
    }, cancellation);

    private sealed class IncompleteAnalysisException([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        : Exception("The complete runtime dependency set could not be established (analysis step " + line + ").") { }

    private sealed class Analysis(IReadOnlyList<HelperImage> images, CancellationToken cancellation)
    {
        private readonly Dictionary<HelperImage, HashSet<string>> required = [];
        // A method is analysed once per set of known constant string arguments (its "frame").
        private readonly HashSet<(HelperImage, MethodDefinitionHandle, string)> visited = [];
        private Compilation? currentCompilation;
        private int examined;

        public void Script(Compilation compilation)
        {
            currentCompilation = compilation;
            if (compilation.GetDiagnostics(cancellation).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)) throw new IncompleteAnalysisException();
            foreach (var tree in compilation.SyntaxTrees)
            {
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot(cancellation).DescendantNodesAndSelf())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (node is TypeOfExpressionSyntax || node is IdentifierNameSyntax { Identifier.ValueText: "dynamic" }) throw new IncompleteAnalysisException();
                    // Disposal and deconstruction may dispatch through interfaces or patterns without
                    // a source invocation. Until their complete dispatch is proven, retain exact-build gating.
                    if (node is UsingStatementSyntax or ParenthesizedVariableDesignationSyntax or
                        AssignmentExpressionSyntax { Left: TupleExpressionSyntax } ||
                        node is LocalDeclarationStatementSyntax declaration && !declaration.UsingKeyword.IsKind(SyntaxKind.None))
                        throw new IncompleteAnalysisException();
                    if (node is CommonForEachStatementSyntax loop)
                    {
                        var info = model.GetForEachStatementInfo(loop);
                        if (info.GetEnumeratorMethod is { } getEnumerator) Method(getEnumerator);
                        if (info.MoveNextMethod is { } moveNext) Method(moveNext);
                        if (info.CurrentProperty?.GetMethod is { } current) Method(current);
                        if (info.DisposeMethod is { } dispose) Method(dispose);
                        if (info.ElementConversion.MethodSymbol is { } elementConversion) Method(elementConversion);
                        if (info.CurrentConversion.MethodSymbol is { } currentConversion) Method(currentConversion);
                    }
                    if (node is AwaitExpressionSyntax awaited)
                    {
                        var info = model.GetAwaitExpressionInfo(awaited);
                        if (info.GetAwaiterMethod is { } getAwaiter)
                        {
                            Method(getAwaiter);
                            // A custom awaiter's continuation callback is another implicit interface call.
                            if (!Framework(getAwaiter.ReturnType.ContainingAssembly.Name)) throw new IncompleteAnalysisException();
                        }
                        if (info.IsCompletedProperty?.GetMethod is { } completed) Method(completed);
                        if (info.GetResultMethod is { } result) Method(result);
                    }
                    if (node is not ExpressionSyntax expression ||
                        node.Parent is MemberAccessExpressionSyntax parent && parent.Name == expression) continue;
                    if (model.GetTypeInfo(expression, cancellation).Type?.TypeKind == TypeKind.Dynamic) throw new IncompleteAnalysisException();
                    if (model.GetConversion(expression, cancellation).MethodSymbol is { } conversion) Method(conversion);
                    // Conditional truth tests (operator true/false) can be implicit parents of the
                    // visible expression rather than its symbol or normal assignment conversion.
                    for (var operation = model.GetOperation(expression, cancellation); operation is not null;
                        operation = operation.Parent is { IsImplicit: true } implicitParent ? implicitParent : null)
                    {
                        var operationMethod = operation switch
                        {
                            IConversionOperation converted => converted.OperatorMethod,
                            IUnaryOperation unary => unary.OperatorMethod,
                            IBinaryOperation binary => binary.OperatorMethod,
                            ICompoundAssignmentOperation compound => compound.OperatorMethod,
                            IIncrementOrDecrementOperation increment => increment.OperatorMethod,
                            _ => null
                        };
                        if (operationMethod is not null) Method(operationMethod);
                    }
                    // Short-circuit user operators also invoke true/false outside their ordinary
                    // binary-operation symbol. Preserve exact-build gating for this custom pattern.
                    if (expression is BinaryExpressionSyntax binaryExpression &&
                        binaryExpression.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression &&
                        model.GetTypeInfo(binaryExpression.Left, cancellation).Type?.SpecialType != SpecialType.System_Boolean)
                        throw new IncompleteAnalysisException();
                    var symbol = model.GetSymbolInfo(expression, cancellation).Symbol;
                    if (symbol is IMethodSymbol method)
                    {
                        // An invocation analyses its target with its constant string arguments, so helper
                        // members chosen by name (After("ResetEffects")) resolve to exact catalog members.
                        // The callee expression of that same invocation is then already covered.
                        if (expression is InvocationExpressionSyntax invocation) Method(method, Arguments(model, invocation, method));
                        else if (expression.Parent is InvocationExpressionSyntax call && call.Expression == expression &&
                            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(call, cancellation).Symbol, method)) { }
                        else Method(method);
                    }
                    else if (symbol is IPropertySymbol property)
                    {
                        var operation = model.GetOperation(expression, cancellation);
                        bool write = operation?.Parent is ISimpleAssignmentOperation assignment && assignment.Target == operation;
                        bool both = operation?.Parent is ICompoundAssignmentOperation or IIncrementOrDecrementOperation;
                        if ((!write || both) && property.GetMethod is { } getter) Method(getter);
                        if ((write || both) && property.SetMethod is { } setter) Method(setter);
                    }
                    else if (symbol is IFieldSymbol field && !field.HasConstantValue && !SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, compilation.Assembly))
                    {
                        // Generated helper runtime access is through methods/properties. Imported mutable fields
                        // and objects could hide an untracked helper call or memory address.
                        if (!Framework(field.ContainingAssembly.Name) && field.ContainingAssembly.Name != typeof(ScriptCompletionGlobals).Assembly.GetName().Name)
                            throw new IncompleteAnalysisException();
                    }
                }
            }
        }

        // IL argument slots (including an instance method's this) holding constant strings.
        private string?[]? Arguments(SemanticModel model, InvocationExpressionSyntax invocation, IMethodSymbol method)
        {
            if (method.ReducedFrom is not null || method.IsExtensionMethod ||
                model.GetOperation(invocation, cancellation) is not IInvocationOperation operation) return null;
            int self = method.IsStatic ? 0 : 1;
            var frame = new string?[method.Parameters.Length + self];
            foreach (var argument in operation.Arguments)
                if (argument.Parameter is { } parameter && argument.ArgumentKind == ArgumentKind.Explicit &&
                    argument.Value.ConstantValue is { HasValue: true, Value: string text })
                    frame[parameter.Ordinal + self] = text;
            return frame.Any(value => value is not null) ? frame : null;
        }

        private void Method(IMethodSymbol method, string?[]? frame = null)
        {
            if (method.ReducedFrom is not null) frame = null;
            method = (method.ReducedFrom ?? method).OriginalDefinition;
            if (method.Locations.Any(location => location.IsInSource)) return; // Every #load/source tree is inspected too.
            string assembly = method.ContainingAssembly.Name;
            var reference = currentCompilation!.GetMetadataReference(method.ContainingAssembly) as PortableExecutableReference;
            var matches = images.Where(image => reference?.FilePath is { } path && image.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) throw new IncompleteAnalysisException();
            if (matches.Length == 1)
            {
                var image = matches[0];
                string key = MethodKey(TypeName(method.ContainingType.OriginalDefinition), method.MetadataName,
                    method.Parameters.Select(parameter => TypeName(parameter.Type) + (parameter.RefKind == RefKind.None ? "" : "&")), method.Arity);
                if (!image.Methods.TryGetValue(key, out var handle)) throw new IncompleteAnalysisException();
                Visit(image, handle, frame is not null && ReachesAfterMember(image, handle) ? frame : null);
                return;
            }
            string type = TypeName(method.ContainingType);
            if (type.StartsWith("System.Reflection.", StringComparison.Ordinal) || type is "System.Type" or "System.Activator" ||
                method.Name == "GetType" || type.StartsWith("System.Runtime.Loader.", StringComparison.Ordinal) ||
                type.StartsWith("System.Linq.Expressions.", StringComparison.Ordinal) || type.StartsWith("System.Runtime.InteropServices.", StringComparison.Ordinal) ||
                type == "System.Delegate" && method.Name == "DynamicInvoke" ||
                type.StartsWith("Microsoft.CSharp.RuntimeBinder.", StringComparison.Ordinal)) throw new IncompleteAnalysisException();
            if (assembly == typeof(AddressRecipe).Assembly.GetName().Name)
            {
                // Input declarations/readers are inert. Raw memory, adapters, native operations, manually
                // assembled runtime requests and direct managed routes cannot claim a complete manifest.
                if (type == "TrainerStudio.Core.ITrainerScriptApi" && method.Name is "get_Cancellation" or "Log" or "ReportState" or "Delay") return;
                if (!type.StartsWith("TrainerStudio.Core.ScriptInputs", StringComparison.Ordinal) &&
                    !type.StartsWith("TrainerStudio.Core.TrainerInputs", StringComparison.Ordinal)) throw new IncompleteAnalysisException();
                return;
            }
            if (assembly == typeof(ScriptCompletionGlobals).Assembly.GetName().Name)
            {
                if (type != typeof(ScriptCompletionGlobals).FullName || method.Name is not
                    ("get_Api" or "get_Cancellation" or "get_Inputs" or "Log" or "ReportState" or "AssetPath" or "Delay" or "Repeat" or "WaitUntil")) throw new IncompleteAnalysisException();
                return;
            }
            if (!Framework(assembly)) throw new IncompleteAnalysisException();
        }

        private void Visit(HelperImage image, MethodDefinitionHandle handle, string?[]? frame = null)
        {
            cancellation.ThrowIfCancellationRequested();
            string frameKey = frame is null ? "" : string.Join("\u0001", frame.Select(value => value ?? "\u0002"));
            if (!visited.Add((image, handle, frameKey))) return;
            if (++examined > 20_000) throw new IncompleteAnalysisException();
            var definition = image.Metadata.GetMethodDefinition(handle);
            if (image.Initializers.TryGetValue(definition.GetDeclaringType(), out var initializer) && initializer != handle) Visit(image, initializer);
            string declaring = image.Names.GetTypeFromDefinition(image.Metadata, definition.GetDeclaringType(), 0);
            string name = image.Metadata.GetString(definition.Name);
            string shortType = declaring[(declaring.LastIndexOf('.') + 1)..];
            if (shortType.StartsWith("GameDynamic", StringComparison.Ordinal) && name != ".ctor" ||
                shortType == "GameRuntime" && name is "Key" or "AfterMember" or "Intrinsic" or "Named" or "NamedValues" or "NamedNew" or "TypeOf" or "FindObjects" or "NewDefault" or "Box")
                throw new IncompleteAnalysisException();
            // Async/iterator entry points contain only compiler plumbing. Their actual game access
            // runs later in MoveNext, which is not necessarily referenced by any call instruction.
            foreach (var stateMachine in image.StateMachines(handle))
                foreach (var generatedMethod in image.Metadata.GetTypeDefinition(stateMachine).GetMethods()) Visit(image, generatedMethod);
            // Framework APIs can invoke a constructed helper object's interface/virtual callbacks
            // (for example IEnumerable.MoveNext) without naming the implementation in the script.
            if (name == ".ctor")
                foreach (var candidate in image.Metadata.GetTypeDefinition(definition.GetDeclaringType()).GetMethods())
                    if ((image.Metadata.GetMethodDefinition(candidate).Attributes & MethodAttributes.Virtual) != 0) Visit(image, candidate);
            if (definition.RelativeVirtualAddress == 0)
            {
                // These generated interfaces only marshal a value or copy an already-declared target.
                // Unsupported flat value structs are rejected when their game descriptor is selected.
                if (shortType == "IGameStruct" && name == "ToRuntimeValue" || shortType == "IGameRetarget" && name == "Retarget") return;
                throw new IncompleteAnalysisException();
            }
            var instructions = Instructions(image.Pe.GetMethodBody(definition.RelativeVirtualAddress).GetILBytes()!).ToArray();
            var targets = BranchTargets(instructions);
            // An argument the method reassigns or takes the address of no longer holds its caller's constant.
            if (frame is not null && instructions.Any(MutatesArgument))
            {
                frame = (string?[])frame.Clone();
                foreach (var instruction in instructions.Where(MutatesArgument))
                    if (Slot(instruction) is int slot && slot < frame.Length) frame[slot] = null;
            }
            for (int position = 0; position < instructions.Length; position++)
            {
                var instruction = instructions[position];
                var previous = position == 0 ? null : instructions[position - 1];
                cancellation.ThrowIfCancellationRequested();
                if (instruction.OpCode.OperandType == OperandType.InlineMethod)
                {
                    var token = MetadataTokens.EntityHandle(instruction.Operand);
                    var target = image.ResolveMethod(token);
                    if (target is { } resolved)
                    {
                        var called = image.Metadata.GetMethodDefinition(resolved);
                        string calledType = image.Names.GetTypeFromDefinition(image.Metadata, called.GetDeclaringType(), 0);
                        string calledName = image.Metadata.GetString(called.Name);
                        bool call = instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt;
                        if (calledType.Split('.').Last() == "GameRuntime" && calledName == "Member")
                        {
                            int index = previous?.Constant ?? throw new IncompleteAnalysisException();
                            if (index < 0 || index >= image.MemberIds.Length) throw new IncompleteAnalysisException();
                            Add(image, image.MemberIds[index]);
                        }
                        else if (call && calledType.Split('.').Last() == "GameRuntime" && calledName == "AfterMember")
                        {
                            // AfterMember(string type, string name, bool method) looks a persistent-rule member
                            // up by name. Only constant names that reach it from the script are provable.
                            var pushed = Pushes(image, instructions, position, 3, targets, frame);
                            if (pushed is not [{ Text: { } type }, { Text: { } memberName }, { Number: 0 or 1 } kind] ||
                                image.AfterMember(type, memberName, kind.Number == 1) is not { } memberId) throw new IncompleteAnalysisException();
                            Add(image, memberId);
                        }
                        else
                        {
                            string?[]? callee = null;
                            if ((instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt || instruction.OpCode == OpCodes.Newobj) &&
                                ReachesAfterMember(image, resolved))
                            {
                                var signature = called.DecodeSignature(image.Names, (object?)null);
                                int slots = signature.ParameterTypes.Length + (signature.Header.IsInstance ? 1 : 0);
                                // newobj supplies its own this; the caller pushes only the parameters.
                                int supplied = instruction.OpCode == OpCodes.Newobj ? signature.ParameterTypes.Length : slots;
                                if (Pushes(image, instructions, position, supplied, targets, frame, partial: true) is { Count: > 0 } values &&
                                    values.Any(value => value.Text is not null))
                                {
                                    callee = new string?[slots];
                                    for (int i = 0; i < values.Count; i++) callee[slots - values.Count + i] = values[i].Text;
                                }
                            }
                            Visit(image, resolved, callee);
                        }
                    }
                    else External(image, token, shortType, name, image.CollectionEnumerators.Contains(definition.GetDeclaringType()));
                }
                else if (instruction.OpCode.OperandType == OperandType.InlineField)
                {
                    if (image.FieldOwner(MetadataTokens.EntityHandle(instruction.Operand)) is { } owner && image.Initializers.TryGetValue(owner, out var fieldInitializer))
                        Visit(image, fieldInitializer);
                }
                else if (instruction.OpCode == OpCodes.Calli) throw new IncompleteAnalysisException();
                else if (instruction.OpCode == OpCodes.Ldstr)
                {
                    string value = image.Metadata.GetUserString(MetadataTokens.UserStringHandle(instruction.Operand & 0x00ffffff));
                    if (image.CatalogMembers.ContainsKey(value)) Add(image, value); // Earlier emitters stored literal member IDs.
                }
            }
        }

        private sealed record Pushed(string? Text, int? Number);

        // The values of the instructions that push the last `count` arguments of the call at `call`.
        // Each accepted instruction pushes one value and pops none, so consecutive ones before the
        // call are exactly its trailing arguments. A branch into the sequence ends it there, since
        // earlier values then depend on the path taken. Without `partial`, all `count` are required.
        private List<Pushed>? Pushes(HelperImage image, Instruction[] instructions, int call, int count, HashSet<int> targets, string?[]? frame, bool partial = false)
        {
            var values = new List<Pushed>();
            if (count <= 0 || targets.Contains(instructions[call].Offset)) return partial ? values : null;
            for (int index = call - 1; index >= 0 && values.Count < count; index--)
            {
                var instruction = instructions[index];
                Pushed? value = instruction.OpCode == OpCodes.Ldstr
                    ? new(image.Metadata.GetUserString(MetadataTokens.UserStringHandle(instruction.Operand & 0x00ffffff)), null)
                    : Argument(instruction) is { } slot ? new(frame is not null && slot < frame.Length ? frame[slot] : null, null)
                    : instruction.Constant is { } number ? new(null, number)
                    : instruction.OpCode == OpCodes.Ldnull ? new(null, null) : null;
                if (value is null) break;
                values.Insert(0, value);
                if (targets.Contains(instruction.Offset)) break;
            }
            return values.Count == count || partial ? values : null;
        }

        // Constant arguments are carried only into helper methods that can reach GameRuntime.AfterMember,
        // so ordinary analysis keeps visiting each method once regardless of its string arguments.
        private readonly Dictionary<(HelperImage, MethodDefinitionHandle), bool> reachesAfter = [];
        private bool ReachesAfterMember(HelperImage image, MethodDefinitionHandle handle, int depth = 0)
        {
            if (reachesAfter.TryGetValue((image, handle), out bool known)) return known;
            if (depth > 16) return false;
            reachesAfter[(image, handle)] = false; // Cycle guard while this method is scanned.
            var definition = image.Metadata.GetMethodDefinition(handle);
            bool result = false;
            if (definition.RelativeVirtualAddress != 0)
                foreach (var instruction in Instructions(image.Pe.GetMethodBody(definition.RelativeVirtualAddress).GetILBytes()!))
                {
                    if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt && instruction.OpCode != OpCodes.Newobj) continue;
                    if (image.ResolveMethod(MetadataTokens.EntityHandle(instruction.Operand)) is not { } callee) continue;
                    var called = image.Metadata.GetMethodDefinition(callee);
                    if (image.Metadata.GetString(called.Name) == "AfterMember" &&
                        image.Names.GetTypeFromDefinition(image.Metadata, called.GetDeclaringType(), 0).Split('.').Last() == "GameRuntime" ||
                        ReachesAfterMember(image, callee, depth + 1)) { result = true; break; }
                }
            return reachesAfter[(image, handle)] = result;
        }

        private static bool MutatesArgument(Instruction instruction) => instruction.OpCode == OpCodes.Starg || instruction.OpCode == OpCodes.Starg_S ||
            instruction.OpCode == OpCodes.Ldarga || instruction.OpCode == OpCodes.Ldarga_S;
        private static int? Slot(Instruction instruction) => instruction.OpCode == OpCodes.Starg_S || instruction.OpCode == OpCodes.Ldarga_S ? instruction.Operand & 0xff :
            instruction.OpCode == OpCodes.Starg || instruction.OpCode == OpCodes.Ldarga ? instruction.Operand & 0xffff : null;

        private static int? Argument(Instruction instruction) =>
            instruction.OpCode.Value >= OpCodes.Ldarg_0.Value && instruction.OpCode.Value <= OpCodes.Ldarg_3.Value ? instruction.OpCode.Value - OpCodes.Ldarg_0.Value :
            instruction.OpCode == OpCodes.Ldarg_S ? instruction.Operand & 0xff : instruction.OpCode == OpCodes.Ldarg ? instruction.Operand & 0xffff : null;

        private static HashSet<int> BranchTargets(Instruction[] instructions)
        {
            var targets = new HashSet<int>();
            foreach (var instruction in instructions)
            {
                if (instruction.OpCode.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                    targets.Add(instruction.Next + instruction.Operand);
                foreach (int relative in instruction.Switch ?? []) targets.Add(instruction.Next + relative);
            }
            return targets;
        }

        private void Add(HelperImage image, string memberId)
        {
            if (!image.CatalogMembers.TryGetValue(memberId, out var member) || member.Module == "TrainerStudio.Runtime") throw new IncompleteAnalysisException();
            // Terraria's runtime binds a constructor by exact signature and token, which a refresh
            // re-resolves like any method. Other runtimes keep constructors on the exact build.
            if (member.Name == ".ctor" && image.Catalog.Runtime != HelperRuntimeKind.ClrFramework || member.ParameterTypes.Any(type => type.EndsWith('&') || type is "System.Object" or "System.Delegate" or "System.MulticastDelegate" ||
                type.StartsWith("System.Func`", StringComparison.Ordinal) || type == "System.Action" || type.StartsWith("System.Action`", StringComparison.Ordinal)) ||
                new[] { member.ValueType }.Concat(member.ParameterTypes).Any(type => type.Contains("System.Nullable`1<", StringComparison.Ordinal))) throw new IncompleteAnalysisException();
            if (image.Catalog.Members.Any(marker => marker.Module == "TrainerStudio.Runtime" && marker.DeclaringType == "TrainerStudio.Runtime.FlatStruct" &&
                (member.ValueType.Contains(marker.Name, StringComparison.Ordinal) || member.ParameterTypes.Any(type => type.Contains(marker.Name, StringComparison.Ordinal)))))
                throw new IncompleteAnalysisException();
            if (!required.TryGetValue(image, out var ids)) required.Add(image, ids = []);
            ids.Add(memberId);
            if (ids.Count > RuntimeRebindingCompatibility.MaximumMembersPerBinding) throw new IncompleteAnalysisException();
        }

        private static void External(HelperImage image, EntityHandle token, string owner, string caller, bool collectionEnumerator)
        {
            var (assembly, type, name) = image.ExternalMethod(token);
            if (assembly == typeof(AddressRecipe).Assembly.GetName().Name)
            {
                if (type == "TrainerStudio.Core.ITrainerScriptApi")
                {
                    if (name == "get_Cancellation") return;
                    bool requestPlumbing = owner == "GameRuntime" && caller is "Call" or "WriteAfter" or "ClearAfter" ||
                        owner.StartsWith("GameCollection`", StringComparison.Ordinal) && caller is "get_Count" or "Page" or "get_Item" or "Set" or "Write" ||
                        collectionEnumerator && caller == "MoveNext";
                    if (name == "RuntimeMember" && requestPlumbing) return;
                    throw new IncompleteAnalysisException();
                }
                if (type is "TrainerStudio.Core.RuntimeValue" or "TrainerStudio.Core.RuntimeTarget" or "TrainerStudio.Core.RuntimePathStep" or
                    "TrainerStudio.Core.RuntimeMemberRequest" or "TrainerStudio.Core.RuntimeMemberResult") return;
                throw new IncompleteAnalysisException();
            }
            if (!Framework(assembly)) throw new IncompleteAnalysisException();
            bool reflected = type.StartsWith("System.Reflection.", StringComparison.Ordinal) || type is "System.Type" or "System.Activator" ||
                type.StartsWith("System.Runtime.Loader.", StringComparison.Ordinal) || type.StartsWith("System.Linq.Expressions.", StringComparison.Ordinal) ||
                type.StartsWith("System.Runtime.InteropServices.", StringComparison.Ordinal) || type == "System.Delegate" && name == "DynamicInvoke" ||
                type.StartsWith("Microsoft.CSharp.RuntimeBinder.", StringComparison.Ordinal);
            if (!reflected) return;
            // Generated plumbing reflects over proxy constructors and serialization resources, never a game object.
            if (owner == "GameRuntime" && caller is "Resource" or "Create" or "IdentityOf" or "FromValue" or "Value" ||
                owner.StartsWith("GameRuntime+", StringComparison.Ordinal) && caller.StartsWith("<Create>", StringComparison.Ordinal)) return;
            throw new IncompleteAnalysisException();
        }

        public List<RuntimeBindingDependency> Dependencies() => required.Select(pair => new RuntimeBindingDependency
        { BindingId = pair.Key.Catalog.BindingId, MemberIds = pair.Value.Order(StringComparer.Ordinal).ToList() }).ToList();
    }

    private sealed class HelperImage : IDisposable
    {
        private readonly Stream stream;
        public string Path { get; }
        public PEReader Pe { get; }
        public MetadataReader Metadata { get; }
        public SignatureNames Names { get; }
        public string AssemblyName { get; }
        public RuntimeBindingCatalog Catalog { get; }
        public Dictionary<string, RuntimeMemberDescriptor> CatalogMembers { get; }
        public string[] MemberIds { get; }
        public Dictionary<string, MethodDefinitionHandle> Methods { get; } = new(StringComparer.Ordinal);
        public Dictionary<TypeDefinitionHandle, MethodDefinitionHandle> Initializers { get; } = [];
        public HashSet<TypeDefinitionHandle> CollectionEnumerators { get; } = [];
        private readonly Dictionary<string, TypeDefinitionHandle> types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> referenceAssemblies = new(StringComparer.Ordinal);

        public HelperImage(string path, RuntimeBindingCatalog catalog)
        {
            Path = System.IO.Path.GetFullPath(path);
            Catalog = catalog;
            CatalogMembers = catalog.Members.ToDictionary(member => member.Id, StringComparer.Ordinal);
            stream = File.OpenRead(path);
            try
            {
                Pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
                Metadata = Pe.GetMetadataReader(); Names = new SignatureNames();
                AssemblyName = Metadata.GetString(Metadata.GetAssemblyDefinition().Name);
                foreach (var handle in Metadata.TypeDefinitions) types.Add(Names.GetTypeFromDefinition(Metadata, handle, 0), handle);
                foreach (var handle in Metadata.TypeReferences)
                {
                    string name = Names.GetTypeFromReference(Metadata, handle, 0);
                    var scope = Metadata.GetTypeReference(handle).ResolutionScope;
                    int depth = 0;
                    while (scope.Kind == HandleKind.TypeReference && depth++ < 64) scope = Metadata.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
                    string assembly = scope.Kind == HandleKind.AssemblyReference ? Metadata.GetString(Metadata.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) : "";
                    if (!referenceAssemblies.TryGetValue(name, out var scopes)) referenceAssemblies.Add(name, scopes = []);
                    scopes.Add(assembly);
                }
                MemberIds = ReadResource("TrainerHelper.Members") is { } resource
                    ? JsonSerializer.Deserialize<string[]>(resource) ?? [] : [];
                if (MemberIds.Any(id => !CatalogMembers.ContainsKey(id))) throw new InvalidDataException("A helper member table does not match its runtime catalog.");
                afterMethods = ReadResource("TrainerHelper.AfterMethods") is { } methods ? JsonSerializer.Deserialize<Dictionary<string, string[]>>(methods) ?? [] : [];
                afterFields = ReadResource("TrainerHelper.AfterFields") is { } hooked ? JsonSerializer.Deserialize<Dictionary<string, string[]>>(hooked) ?? [] : [];
                keyParents = ReadResource("TrainerHelper.KeyParents") is { } parents ? JsonSerializer.Deserialize<Dictionary<string, string>>(parents) ?? [] : [];
                foreach (var handle in Metadata.MethodDefinitions)
                {
                    var method = Metadata.GetMethodDefinition(handle);
                    if (Metadata.GetString(method.Name) == ".cctor") Initializers.Add(method.GetDeclaringType(), handle);
                    var signature = method.DecodeSignature(Names, (object?)null);
                    string key = MethodKey(Names.GetTypeFromDefinition(Metadata, method.GetDeclaringType(), 0), Metadata.GetString(method.Name), signature.ParameterTypes, signature.GenericParameterCount);
                    if (!Methods.TryAdd(key, handle)) throw new InvalidDataException("The generated helper contains duplicate method identities.");
                }
            }
            catch { stream.Dispose(); throw; }
        }

        private readonly Dictionary<string, string[]> afterMethods = [], afterFields = [];
        private readonly Dictionary<string, string> keyParents = [];

        /// <summary>The generated GameRuntime.AfterMember lookup, read from this helper's own tables.</summary>
        public string? AfterMember(string type, string name, bool method)
        {
            var members = method ? afterMethods : afterFields;
            for (int depth = 0; depth < 64; depth++)
            {
                if (members.TryGetValue(type + "|" + name, out var matches)) return matches is [var only] ? only : null;
                if (!keyParents.TryGetValue(type, out var parent)) break;
                type = parent;
            }
            return null;
        }

        private byte[]? ReadResource(string name)
        {
            foreach (var handle in Metadata.ManifestResources)
            {
                var resource = Metadata.GetManifestResource(handle);
                if (!resource.Implementation.IsNil || Metadata.GetString(resource.Name) != name) continue;
                var block = Pe.GetSectionData(Pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
                var reader = block.GetReader(checked((int)resource.Offset), block.Length - checked((int)resource.Offset));
                int length = reader.ReadInt32();
                if (length < 0 || length > 16 * 1024 * 1024 || length > reader.RemainingBytes) throw new InvalidDataException("The helper member table is too large or malformed.");
                return reader.ReadBytes(length);
            }
            return null;
        }

        public IEnumerable<TypeDefinitionHandle> StateMachines(MethodDefinitionHandle handle)
        {
            var method = Metadata.GetMethodDefinition(handle);
            foreach (var attributeHandle in method.GetCustomAttributes())
            {
                var attribute = Metadata.GetCustomAttribute(attributeHandle);
                EntityHandle owner = attribute.Constructor.Kind switch
                {
                    HandleKind.MethodDefinition => Metadata.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
                    HandleKind.MemberReference => Metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
                    _ => throw new IncompleteAnalysisException()
                };
                if (Names.Type(Metadata, owner) is not ("System.Runtime.CompilerServices.AsyncStateMachineAttribute" or
                    "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")) continue;
                var value = Metadata.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1) throw new IncompleteAnalysisException();
                string name = value.ReadSerializedString() ?? throw new IncompleteAnalysisException();
                int assembly = name.IndexOf(',');
                if (assembly >= 0) name = name[..assembly];
                if (!types.TryGetValue(name, out var stateMachine)) throw new IncompleteAnalysisException();
                string declaring = Names.GetTypeFromDefinition(Metadata, method.GetDeclaringType(), 0);
                if (declaring.Split('.').Last().StartsWith("GameCollection`", StringComparison.Ordinal) && Metadata.GetString(method.Name) == "GetEnumerator")
                    CollectionEnumerators.Add(stateMachine);
                yield return stateMachine;
            }
        }

        public MethodDefinitionHandle? ResolveMethod(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.MethodSpecification) return ResolveMethod(Metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
            if (handle.Kind == HandleKind.MethodDefinition) return (MethodDefinitionHandle)handle;
            if (handle.Kind != HandleKind.MemberReference) throw new IncompleteAnalysisException();
            var reference = Metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (reference.Parent.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return null;
            string type = Names.Type(Metadata, reference.Parent);
            type = DefinitionTypeName(type);
            var signature = reference.DecodeMethodSignature(Names, (object?)null);
            string key = MethodKey(type, Metadata.GetString(reference.Name), signature.ParameterTypes, signature.GenericParameterCount);
            if (Methods.TryGetValue(key, out var method)) return method;
            // An unresolved helper method is not an external framework call.
            if (types.ContainsKey(type)) throw new IncompleteAnalysisException();
            return null;
        }

        public TypeDefinitionHandle? FieldOwner(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.FieldDefinition) return Metadata.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType();
            if (handle.Kind != HandleKind.MemberReference) throw new IncompleteAnalysisException();
            string type = Names.Type(Metadata, Metadata.GetMemberReference((MemberReferenceHandle)handle).Parent);
            type = DefinitionTypeName(type);
            return types.TryGetValue(type, out var owner) ? owner : null;
        }

        public (string Assembly, string Type, string Name) ExternalMethod(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.MethodSpecification) return ExternalMethod(Metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
            if (handle.Kind != HandleKind.MemberReference) throw new IncompleteAnalysisException();
            var reference = Metadata.GetMemberReference((MemberReferenceHandle)handle);
            string type = Names.Type(Metadata, reference.Parent);
            type = DefinitionTypeName(type);
            if (!referenceAssemblies.TryGetValue(type, out var assemblies) || assemblies.Count != 1) throw new IncompleteAnalysisException();
            return (assemblies.Single(), type, Metadata.GetString(reference.Name));
        }

        public void Dispose() { Pe.Dispose(); stream.Dispose(); }
    }

    private sealed record Instruction(OpCode OpCode, int Operand, int? Constant, int Offset, int Next, int[]? Switch = null);
    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(op => op.Value);

    private static IEnumerable<Instruction> Instructions(byte[] bytes)
    {
        int offset = 0;
        while (offset < bytes.Length)
        {
            int start = offset;
            short code = bytes[offset++];
            if (code == 0xfe) { if (offset >= bytes.Length) throw new IncompleteAnalysisException(); code = (short)(0xfe00 | bytes[offset++]); }
            if (!OpCodesByValue.TryGetValue(code, out var op)) throw new IncompleteAnalysisException();
            int size = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => offset <= bytes.Length - 4 ? checked(4 + BitConverter.ToInt32(bytes, offset) * 4) : throw new IncompleteAnalysisException(),
                _ => 4
            };
            if (size < 0 || offset > bytes.Length - size) throw new IncompleteAnalysisException();
            int operand = size >= 4 ? BitConverter.ToInt32(bytes, offset) : size == 1 ? (sbyte)bytes[offset] : size == 2 ? BitConverter.ToUInt16(bytes, offset) : 0;
            int? constant = op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S ? operand :
                op.Value >= OpCodes.Ldc_I4_M1.Value && op.Value <= OpCodes.Ldc_I4_8.Value ? op.Value - OpCodes.Ldc_I4_0.Value : null;
            int[]? cases = null;
            if (op.OperandType == OperandType.InlineSwitch)
            {
                cases = new int[operand];
                for (int i = 0; i < operand; i++) cases[i] = BitConverter.ToInt32(bytes, offset + 4 + i * 4);
            }
            yield return new(op, operand, constant, start, offset + size, cases);
            offset += size;
        }
    }

    private static bool Framework(string assembly) => assembly is "mscorlib" or "netstandard" or "System" or "Microsoft.CSharp" || assembly.StartsWith("System.", StringComparison.Ordinal);
    private static string DefinitionTypeName(string type)
    {
        // Compiler-generated nested names contain <Method>; only the following <type arguments>
        // is a constructed generic suffix, not part of the definition's metadata name.
        for (int index = type.IndexOf('<'); index >= 0; index = type.IndexOf('<', index + 1))
            if (index > 0 && type[index - 1] != '+' && type[index - 1] != '.') return type[..index];
        return type;
    }
    private static string MethodKey(string type, string name, IEnumerable<string> parameters, int arity) => type + "|" + name + "|" + arity + "|" + string.Join(",", parameters);
    private static string TypeName(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => TypeName(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]",
        IPointerTypeSymbol pointer => TypeName(pointer.PointedAtType) + "*",
        ITypeParameterSymbol parameter => (parameter.TypeParameterKind == TypeParameterKind.Method ? "!!" : "!") + parameter.Ordinal,
        INamedTypeSymbol named => (named.ContainingType is { } parent ? TypeName(parent.OriginalDefinition) + "+" :
            named.ContainingNamespace.IsGlobalNamespace ? "" : named.ContainingNamespace.ToDisplayString() + ".") + named.MetadataName +
            (named.IsGenericType && !SymbolEqualityComparer.Default.Equals(named, named.OriginalDefinition) ? "<" + string.Join(",", named.TypeArguments.Select(TypeName)) + ">" : ""),
        _ => throw new IncompleteAnalysisException()
    };

    private sealed class SignatureNames : ISignatureTypeProvider<string, object?>
    {
        public string Type(MetadataReader reader, EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0),
            _ => throw new IncompleteAnalysisException()
        };
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            return (type.IsNested ? GetTypeFromDefinition(reader, type.GetDeclaringType(), 0) + "+" :
                type.Namespace.IsNil ? "" : reader.GetString(type.Namespace) + ".") + reader.GetString(type.Name);
        }
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            return (type.ResolutionScope.Kind == HandleKind.TypeReference ? GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0) + "+" :
                type.Namespace.IsNil ? "" : reader.GetString(type.Namespace) + ".") + reader.GetString(type.Name);
        }
        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) => reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', shape.Rank - 1) + "]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => throw new IncompleteAnalysisException();
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? context, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool required) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + typeCode;
        public string GetSZArrayType(string elementType) => elementType + "[]";
    }
}
