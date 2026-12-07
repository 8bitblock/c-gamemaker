using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record ScriptInputPreview(List<TrainerParameter> Parameters, bool ScriptDefinesInputs);

public sealed class ScriptInputDeclarationException(string message, int line, int column) : ArgumentException(message)
{
    public int Line { get; } = line;
    public int Column { get; } = column;
}

/// <summary>Reads literal UI declarations as C# metadata. Never emits or executes user code.</summary>
public static class ScriptInputDeclarations
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest, kind: SourceCodeKind.Script);
    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => System.IO.Path.GetFileName(path) is "System.Private.CoreLib.dll" or "System.Runtime.dll" or "netstandard.dll")
            .Append(typeof(ScriptInputs).Assembly.Location).Append(typeof(object).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        return paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
    });

    public static TrainerControl Apply(TrainerControl control)
    {
        if (control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) return control;
        var preview = Preview(control.Script, control.Kind == ControlKind.ScriptToggle ? control.DisableScript : null,
            control.Parameters, control.ScriptDefinesInputs);
        return control with { Parameters = preview.Parameters, ScriptDefinesInputs = preview.ScriptDefinesInputs };
    }

    public static ScriptInputPreview Preview(string code, string? disableCode = null,
        IReadOnlyList<TrainerParameter>? parameters = null, bool scriptDefinesInputs = false)
    {
        var declarations = Read(code).Concat(disableCode is null ? [] : Read(disableCode)).ToList();
        bool ownsInputs = scriptDefinesInputs || declarations.Count > 0;
        if (!ownsInputs) ScriptInputValidation.ValidateDefinitions(parameters ?? []);
        var result = ownsInputs ? Merge(declarations) : (parameters ?? []).Select(Clone).ToList();
        if (!scriptDefinesInputs && declarations.Count > 0 && parameters is { Count: > 0 })
        {
            ScriptInputValidation.ValidateDefinitions(parameters);
            var reads = LegacyReads(code).Concat(disableCode is null ? [] : LegacyReads(disableCode)).ToHashSet(StringComparer.Ordinal);
            var missing = parameters.Where(p => reads.Contains(p.Key) && result.All(d => d.Key != p.Key)).Select(p => $"'{p.Key}'").ToArray();
            if (missing.Length > 0)
                throw new ArgumentException($"Add a one-line Inputs.Text, Inputs.Toggle, Inputs.Choice, Inputs.Number<T> or Inputs.Slider declaration for existing input(s) {string.Join(", ", missing)} before switching to script-defined inputs. These inputs are still read with Inputs.Get<T>.");
        }
        ScriptInputValidation.ValidateDefinitions(result);
        return new(result, ownsInputs);
    }

    /// <summary>Raw runs contain one toggle side. Keep the other side's known inputs while updating this side's declarations.</summary>
    public static List<TrainerParameter> ForRun(string code, IReadOnlyList<TrainerParameter>? parameters)
    {
        ScriptInputValidation.ValidateDefinitions(parameters ?? []);
        var declared = Merge(Read(code));
        var result = (parameters ?? []).Where(p => declared.All(d => d.Key != p.Key)).Select(Clone).Concat(declared).ToList();
        ScriptInputValidation.ValidateDefinitions(result);
        return result;
    }

    private static List<TrainerParameter> Merge(IEnumerable<TrainerParameter> declarations)
    {
        var result = new List<TrainerParameter>();
        foreach (var declaration in declarations)
        {
            var existing = result.FirstOrDefault(item => item.Key == declaration.Key);
            if (existing is null) result.Add(declaration);
            else if (existing with { Choices = declaration.Choices } != declaration || !existing.Choices.SequenceEqual(declaration.Choices))
                throw new ArgumentException($"Input '{declaration.Key}' has conflicting declarations. Use identical settings wherever it appears, including On and Off scripts.");
        }
        return result;
    }

    private static TrainerParameter Clone(TrainerParameter parameter) => parameter with { Choices = parameter.Choices.Select(c => c with { }).ToList() };

    private static List<TrainerParameter> Read(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length > 1_000_000) throw new ArgumentException("Script input discovery supports scripts up to 1,000,000 characters.");
        var root = CSharpSyntaxTree.ParseText(code, ParseOptions).GetRoot();
        var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsDeclaration).ToArray();
        if (calls.Length == 0) return [];
        if (calls.Length > 64) throw Error(calls[64], "Use at most 32 distinct script inputs and at most 64 input declarations per script.");
        if (root.DescendantNodes().Any(node => node switch
        {
            VariableDeclaratorSyntax variable => variable.Identifier.ValueText == "Inputs",
            ParameterSyntax parameter => parameter.Identifier.ValueText == "Inputs",
            PropertyDeclarationSyntax property => property.Identifier.ValueText == "Inputs",
            UsingDirectiveSyntax directive => directive.Alias?.Name.Identifier.ValueText == "Inputs",
            _ => false
        })) throw Error(calls[0], "The name Inputs is reserved for script inputs. Rename the local variable, parameter, member or alias.");

        foreach (var call in calls)
        {
            if (call.ContainsDiagnostics) throw Error(call, "Finish the input declaration before using it.");
            var name = ((MemberAccessExpressionSyntax)call.Expression).Name;
            bool choice = name.Identifier.ValueText == "Choice";
            if (call.ArgumentList.Arguments.Any(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None) || !(choice ? IsChoiceSetting(argument.Expression) : IsLiteral(argument.Expression))))
                throw Error(call, "Input settings must be literals. Choices also allow literal arrays and enum constants; put game logic after the declaration.");
            if (name is GenericNameSyntax generic && generic.TypeArgumentList.Arguments.Any(type => !(choice ? type is NameSyntax or PredefinedTypeSyntax : IsNumericTypeName(type))))
                throw Error(call, "Numeric inputs support C# integer, float and double types.");
        }

        // Bind declaration expressions and enum constants only. No user methods,
        // directives, helper code, constructors or attributes are emitted or run.
        // Roslyn supplies exact numeric inference and enum underlying values.
        string expressions = string.Join("\n", calls.Select(call =>
            $"new global::TrainerStudio.Core.ScriptInputs().{((MemberAccessExpressionSyntax)call.Expression).Name.WithoutTrivia()}{call.ArgumentList.WithoutTrivia()};"));
        string enums = string.Join("\n", root.ChildNodes().OfType<EnumDeclarationSyntax>().Select(declaration =>
            declaration.WithAttributeLists(default).WithMembers(SyntaxFactory.SeparatedList(declaration.Members.Select(member => member.WithAttributeLists(default)))).WithoutTrivia().ToFullString()));
        var tree = CSharpSyntaxTree.ParseText("using System;\n" + enums + "\nclass InputDeclarations { void Read() {\n" + expressions + "\n} }", new CSharpParseOptions(LanguageVersion.Latest));
        var compilation = CSharpCompilation.Create("InputDeclarations", [tree], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);
        var boundCalls = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single().DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var result = new List<TrainerParameter>();
        for (int index = 0; index < calls.Length; index++)
        {
            var original = calls[index];
            var bound = boundCalls[index];
            var error = model.GetDiagnostics(bound.Span).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (error is not null) throw Error(original, "Invalid input declaration: " + error.GetMessage(CultureInfo.InvariantCulture));
            if (model.GetOperation(bound) is not IInvocationOperation operation || operation.TargetMethod.ContainingType.ToDisplayString() != "TrainerStudio.Core.ScriptInputs")
                throw Error(original, "Use Inputs.Text, Inputs.Toggle, Inputs.Choice, Inputs.Number<T> or Inputs.Slider with literal settings.");
            var values = operation.Arguments.ToDictionary(argument => argument.Parameter!.Name, argument => argument.Value);
            object? Constant(string name) => ReadConstant(values[name], original);
            string key = Constant("key") as string ?? throw Error(original, "Input keys must be quoted strings.");
            string label = Constant("label") as string ?? key;
            bool text = operation.TargetMethod.Name == "Text";
            bool toggle = operation.TargetMethod.Name == "Toggle";
            bool choice = operation.TargetMethod.Name == "Choice";
            bool textChoices = choice && operation.TargetMethod.ReturnType.SpecialType == SpecialType.System_String;
            var selectedType = operation.TargetMethod.ReturnType;
            var definition = new TrainerParameter
            {
                Key = key, Label = label, Kind = text ? TrainerParameterKind.Identifier : toggle ? TrainerParameterKind.Boolean : choice ? TrainerParameterKind.Choice : TrainerParameterKind.Number,
                ValueKind = text || toggle || textChoices ? ValueKind.Int32 : ValueType(selectedType is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } ? underlying : selectedType, original),
                DefaultValue = Format(Constant("defaultValue")), UseSlider = operation.TargetMethod.Name == "Slider", TextChoices = textChoices
            };
            if (Constant("defaultValue") is null) throw Error(original, "Input defaults cannot be null.");
            if (choice)
            {
                var options = ReadArray(values["choices"], original);
                var labels = values["labels"].ConstantValue is { HasValue: true, Value: null } ? null : ReadArray(values["labels"], original);
                if (labels is not null && (labels.Count != options.Count || labels.Any(value => value is not string)))
                    throw Error(original, "Choice labels must be strings with exactly one label per choice.");
                if (options.Any(value => value is null)) throw Error(original, "Choice values cannot be null.");
                definition.Choices = options.Select((value, option) => new TrainerParameterChoice
                {
                    Value = Format(value),
                    Label = labels is not null ? (string)labels[option]! : EnumLabel(selectedType, value) ?? Format(value)
                }).ToList();
            }
            if (definition.UseSlider)
            {
                definition.Minimum = Format(Constant("minimum")); definition.Maximum = Format(Constant("maximum")); definition.Step = Format(Constant("step"));
            }
            try
            {
                ScriptInputValidation.ValidateDefinitions([definition]);
                definition.DefaultValue = ScriptInputValidation.Normalize(definition, definition.DefaultValue);
                if (choice) foreach (var option in definition.Choices) option.Value = ScriptInputValidation.Normalize(definition, option.Value);
            }
            catch (Exception invalid) when (invalid is ArgumentException or OverflowException or FormatException)
            { throw Error(original, invalid.Message); }
            result.Add(definition);
        }
        return result;
    }

    private static IEnumerable<string> LegacyReads(string code)
    {
        foreach (var call in CSharpSyntaxTree.ParseText(code, ParseOptions).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax member || !IsInputReceiver(member.Expression)
                || member.Name.Identifier.ValueText != "Get" || call.ArgumentList.Arguments.Count != 1) continue;
            ExpressionSyntax expression = call.ArgumentList.Arguments[0].Expression;
            while (expression is ParenthesizedExpressionSyntax parentheses) expression = parentheses.Expression;
            if (expression is LiteralExpressionSyntax { Token.Value: string key }) yield return key;
        }
    }

    private static bool IsInputReceiver(ExpressionSyntax expression) => expression is IdentifierNameSyntax { Identifier.ValueText: "Inputs" }
        or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: "Inputs" };

    private static bool IsDeclaration(InvocationExpressionSyntax call) => call.Expression is MemberAccessExpressionSyntax member
        && IsInputReceiver(member.Expression)
        && member.Name.Identifier.ValueText is "Text" or "Toggle" or "Choice" or "Number" or "Slider";

    private static object? ReadConstant(IOperation operation, SyntaxNode node) => operation.ConstantValue.HasValue
        ? operation.ConstantValue.Value : throw Error(node, "Input settings must be literal values or enum constants. Helper enums can use numeric choices and an explicit cast after the declaration.");

    private static IReadOnlyList<object?> ReadArray(IOperation operation, SyntaxNode node)
    {
        while (operation is IConversionOperation conversion) operation = conversion.Operand;
        var elements = operation switch
        {
            IArrayCreationOperation { Initializer: { } initializer } => initializer.ElementValues,
            ICollectionExpressionOperation collection => collection.Elements,
            _ => throw Error(node, "Supply choices and labels as a literal array, such as new[] { 1, 2 }, or a collection expression.")
        };
        if (elements.Length is < 1 or > 256) throw Error(node, "Use between 1 and 256 choices.");
        return elements.Select(element => ReadConstant(element, node)).ToArray();
    }

    private static string? EnumLabel(ITypeSymbol type, object? value) => type.TypeKind == TypeKind.Enum
        ? type.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, value))?.Name : null;

    private static bool IsChoiceSetting(ExpressionSyntax expression) => expression switch
    {
        ArrayCreationExpressionSyntax array => array.Type.RankSpecifiers.Count == 1 && array.Type.RankSpecifiers[0].Rank == 1 &&
            array.Type.RankSpecifiers[0].Sizes.All(size => size is OmittedArraySizeExpressionSyntax) &&
            array.Initializer is { Expressions.Count: <= 256 } initializer && initializer.Expressions.All(IsChoiceScalar),
        ImplicitArrayCreationExpressionSyntax array => array.Commas.Count == 0 && array.Initializer.Expressions.Count <= 256 && array.Initializer.Expressions.All(IsChoiceScalar),
        CollectionExpressionSyntax collection => collection.Elements.Count <= 256 && collection.Elements.All(element => element is ExpressionElementSyntax item && IsChoiceScalar(item.Expression)),
        _ => IsChoiceScalar(expression)
    };

    private static bool IsChoiceScalar(ExpressionSyntax expression) => IsLiteral(expression) || expression switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax member => member.Expression is NameSyntax || IsChoiceScalar(member.Expression),
        ParenthesizedExpressionSyntax parentheses => IsChoiceScalar(parentheses.Expression),
        CastExpressionSyntax cast => cast.Type is NameSyntax or PredefinedTypeSyntax && IsChoiceScalar(cast.Expression),
        _ => false
    };

    private static bool IsLiteral(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax => true,
        PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.UnaryMinusExpression) || unary.IsKind(SyntaxKind.UnaryPlusExpression) => IsLiteral(unary.Operand),
        ParenthesizedExpressionSyntax parentheses => IsLiteral(parentheses.Expression),
        CastExpressionSyntax cast => IsNumericTypeName(cast.Type) && IsLiteral(cast.Expression),
        _ => false
    };

    private static bool IsNumericTypeName(TypeSyntax type) => type.WithoutTrivia().ToString().Replace("global::", "", StringComparison.Ordinal) is
        "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or "float" or "double"
        or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double";

    private static ValueKind ValueType(ITypeSymbol type, SyntaxNode node) => type.SpecialType switch
    {
        SpecialType.System_SByte => ValueKind.Int8, SpecialType.System_Byte => ValueKind.UInt8,
        SpecialType.System_Int16 => ValueKind.Int16, SpecialType.System_UInt16 => ValueKind.UInt16,
        SpecialType.System_Int32 => ValueKind.Int32, SpecialType.System_UInt32 => ValueKind.UInt32,
        SpecialType.System_Int64 => ValueKind.Int64, SpecialType.System_UInt64 => ValueKind.UInt64,
        SpecialType.System_Single => ValueKind.Float32, SpecialType.System_Double => ValueKind.Float64,
        _ => throw Error(node, "Numeric inputs support C# integer, float and double types.")
    };
    private static string Format(object? value) => value is float single ? single.ToString("R", CultureInfo.InvariantCulture)
        : value is double number ? number.ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static ScriptInputDeclarationException Error(SyntaxNode node, string message)
    {
        var start = node.GetLocation().GetLineSpan().StartLinePosition;
        return new(message, start.Line + 1, start.Character + 1);
    }
}
