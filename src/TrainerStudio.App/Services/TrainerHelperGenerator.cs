using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record TrainerHelperBuild(string Directory, string DllPath, string SourcePath, string ExamplePath, string XmlPath, string PdbPath)
{
    public string? ReferenceSourcePath { get; init; }
    internal void Discard()
    {
        foreach (string file in new[] { DllPath, SourcePath, ReferenceSourcePath ?? SourcePath, ExamplePath, XmlPath, PdbPath, Path.Combine(Directory, "helper.json") })
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        try { System.IO.Directory.Delete(Directory, recursive: false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Generates helper code from numeric recipes without inspecting or executing a target.</summary>
public static class TrainerHelperGenerator
{
    public const int MaximumFields = 32;
    private const int MaximumScriptLength = 1_000_000;
    private static readonly string[] MemberPrefixes = ["Read", "Set", "Add", "Toggle", "Freeze", "Recipe", "Resolve", "Validate", "ReadAt", "WriteAt", "Report", "Apply", "Request"];
    private static readonly string[] ReservedMembers = ["_api", "InspectAll", "Read", "Set", "CheckRecipe", "CheckValue", "LogGeneric"];

    public static void Validate(TrainerHelperDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (RustPlannerClient.Enabled) { RustPlannerClient.Invoke(new { Operation = "validateRecipe", Definition = definition }); return; }
        if (definition.Id == Guid.Empty) throw new ArgumentException("A helper identity is required.");
        ValidateIdentifier(definition.ClassName, "Helper class name");
        if (ReservedMembers.Contains(definition.ClassName, StringComparer.Ordinal) || definition.ClassName is "System" or "TrainerStudio" or "Api" or "Cancellation")
            throw new ArgumentException("That helper class name conflicts with a generated member or required script API. Use a name such as GameHelper.");
        string filename = definition.ClassName.ToUpperInvariant();
        if (filename is "CON" or "PRN" or "AUX" or "NUL" ||
            filename.Length == 4 && (filename.StartsWith("COM", StringComparison.Ordinal) || filename.StartsWith("LPT", StringComparison.Ordinal)) && filename[3] is >= '1' and <= '9')
            throw new ArgumentException("That helper class name is reserved by Windows. Use a name such as GameHelper.");
        if (definition.Fields is null || definition.Fields.Count > MaximumFields)
            throw new ArgumentException($"A helper can contain up to {MaximumFields} named values.");
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var members = new HashSet<string>(ReservedMembers, StringComparer.Ordinal) { definition.ClassName };
        foreach (var field in definition.Fields)
        {
            if (field is null || field.Id == Guid.Empty || !ids.Add(field.Id)) throw new ArgumentException("Helper values need distinct identities.");
            ValidateIdentifier(field.Name, "Value name");
            if (!names.Add(field.Name)) throw new ArgumentException($"Value name '{field.Name}' is repeated.");
            foreach (var prefix in MemberPrefixes)
                if (!members.Add(prefix + field.Name)) throw new ArgumentException($"Value '{field.Name}' would create a duplicate helper member. Use another name.");
            if (!Enum.IsDefined(field.ValueKind)) throw new ArgumentException($"'{field.Name}' has an unsupported numeric type.");
            if (field.Managed is { } managed)
            {
                if (field.ValueKind != managed.ValueKind) throw new ArgumentException($"'{field.Name}' has a different numeric type from its managed field.");
                ManagedFieldValidation.Validate(new ManagedFieldRequest(managed, Minimum: field.Minimum ?? "", Maximum: field.Maximum ?? ""));
                continue;
            }
            ValidateRecipe(field.Name, field.Recipe);
            string minimum = field.Minimum?.Trim() ?? "", maximum = field.Maximum?.Trim() ?? "";
            if (minimum.Length > 100 || maximum.Length > 100) throw new ArgumentException("Numeric bounds are too long.");
            if (minimum.Length != 0) _ = ValueLiteral(field.ValueKind, minimum);
            if (maximum.Length != 0) _ = ValueLiteral(field.ValueKind, maximum);
            if (minimum.Length != 0 && maximum.Length != 0 && Compare(field.ValueKind, minimum, maximum) > 0)
                throw new ArgumentException($"'{field.Name}' has a minimum greater than its maximum.");
        }
    }

    private static void ValidateIdentifier(string? value, string label)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || !(char.IsAsciiLetter(value[0]) || value[0] == '_') ||
            value.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
            SyntaxFacts.GetKeywordKind(value) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(value) != SyntaxKind.None)
            throw new ArgumentException($"{label} must be a C# name of 1–64 letters, digits, or underscores, beginning with a letter or underscore, and not a keyword.");
    }

    private static void ValidateRecipe(string name, AddressRecipe? recipe)
    {
        if (recipe is null || !Enum.IsDefined(recipe.Kind) || recipe.Kind == AddressKind.Absolute)
            throw new ArgumentException($"'{name}' needs a module, pointer, or pattern recipe. A raw address cannot be reused after restarting.");
        if (string.IsNullOrWhiteSpace(recipe.Module) || recipe.Module.Length > 1024 || recipe.Module.Any(char.IsControl))
            throw new ArgumentException($"'{name}' needs a valid module name or path.");
        if (recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 32 || recipe.Kind == AddressKind.PointerChain && recipe.PointerOffsets.Count == 0)
            throw new ArgumentException($"'{name}' needs 1–32 offsets for a pointer recipe.");
        if (recipe.Pattern?.Length > 16_384) throw new ArgumentException($"'{name}' has an oversized byte pattern.");
        if (recipe.Kind == AddressKind.ModuleOffset && recipe.Offset < 0)
            throw new ArgumentException($"'{name}' has a negative module offset.");
        if (recipe.PatternRelative32 && recipe.Kind != AddressKind.PatternPointerChain)
            throw new ArgumentException($"'{name}' needs a PatternPointerChain recipe for a relative address.");
        if (recipe.Kind == AddressKind.PatternPointerChain && recipe.PointerOffsets.Count == 0 && !recipe.PatternRelative32)
            throw new ArgumentException($"'{name}' needs pointer offsets or a relative address for a pattern pointer recipe.");
        if (recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain)
        {
            var parts = (recipe.Pattern ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 4096 || parts.All(p => p is "?" or "??") ||
                parts.Any(p => p is not ("?" or "??") && (p.Length != 2 || !p.All(Uri.IsHexDigit))))
                throw new ArgumentException($"'{name}' needs a byte pattern with at least one concrete byte.");
        }
    }

    public static string GenerateSource(TrainerHelperDefinition definition, bool includeGenericMethods = true)
    {
        if (RustPlannerClient.Enabled) return RustPlannerClient.Invoke(new { Operation = "recipe", Definition = definition, IncludeGenericMethods = includeGenericMethods })["referenceSource"]!.GetValue<string>();
        Validate(definition);
        var source = new StringBuilder();
        source.AppendLine("// Generated locally by Trainer Maker. Test each recipe in the game and after restarting.");
        source.AppendLine("// Multi-value changes are sequential; game-specific physics and invariants still apply.");
        source.AppendLine($"/// <summary>Typed access to the {definition.ClassName} numeric recipes through the trainer broker.</summary>");
        source.AppendLine($"public sealed class {definition.ClassName}");
        source.AppendLine("{");
        source.AppendLine("    private readonly global::TrainerStudio.Core.ITrainerScriptApi _api;");
        source.AppendLine("    /// <summary>Connects this helper to the current script's brokered API.</summary>");
        source.AppendLine($"    public {definition.ClassName}(global::TrainerStudio.Core.ITrainerScriptApi api) => _api = api ?? throw new global::System.ArgumentNullException(nameof(api));");
        source.AppendLine("    /// <summary>Reads and reports all named values using their current recipes.</summary>");
        source.AppendLine("    public void InspectAll()");
        source.AppendLine("    {");
        if (definition.Fields.Count == 0)
            source.AppendLine("        _api.Log(\"Helper ready. Add named values in Helper builder, or use Read<T>(recipe) and Set<T>(recipe, value) with a verified persistent recipe.\");");
        foreach (var field in definition.Fields)
            if (field.Managed is not null)
                source.AppendLine($"        try {{ Read{field.Name}(); }} catch (global::System.OperationCanceledException) {{ throw; }} catch (global::System.Exception error) {{ _api.Log({Literal(field.Name + " unavailable: ")} + error.Message); }}");
            else source.AppendLine($"        Read{field.Name}();");
        source.AppendLine("    }");
        if (includeGenericMethods) AppendGenericMethods(source);
        foreach (var field in definition.Fields) AppendField(source, definition, field);
        source.AppendLine("}");
        if (source.Length > MaximumScriptLength - 10_000) throw new ArgumentException("The generated helper is too large. Use fewer or smaller recipes.");
        return source.ToString();
    }

    private static void AppendGenericMethods(StringBuilder source) => source.AppendLine("""

        /// <summary>Reads an integer or floating-point value from a verified persistent recipe. This method does not discover addresses.</summary>
        public T Read<T>(global::TrainerStudio.Core.AddressRecipe recipe) where T : struct
        {
            CheckValue(default(T));
            recipe = CheckRecipe(recipe);
            _api.Cancellation.ThrowIfCancellationRequested();
            ulong address = _api.Resolve(recipe);
            _api.Cancellation.ThrowIfCancellationRequested();
            T value = CheckValue(_api.Read<T>(address));
            LogGeneric(address, value);
            return value;
        }

        /// <summary>Sets an integer or floating-point value and verifies read-back at the same resolved address. Supply a verified persistent recipe.</summary>
        public T Set<T>(global::TrainerStudio.Core.AddressRecipe recipe, T value) where T : struct
        {
            CheckValue(value);
            recipe = CheckRecipe(recipe);
            _api.Cancellation.ThrowIfCancellationRequested();
            ulong address = _api.Resolve(recipe);
            _api.Cancellation.ThrowIfCancellationRequested();
            CheckValue(_api.Read<T>(address));
            _api.Cancellation.ThrowIfCancellationRequested();
            _api.Write<T>(address, value);
            _api.Cancellation.ThrowIfCancellationRequested();
            T actual = CheckValue(_api.Read<T>(address));
            if (!global::System.Collections.Generic.EqualityComparer<T>.Default.Equals(actual, value))
                throw new global::System.InvalidOperationException("Read-back did not match the requested value. Inspect before retrying; the game may have changed it.");
            LogGeneric(address, actual);
            return actual;
        }

        private static T CheckValue<T>(T value) where T : struct
        {
            var type = typeof(T);
            if (type != typeof(sbyte) && type != typeof(byte) && type != typeof(short) && type != typeof(ushort) &&
                type != typeof(int) && type != typeof(uint) && type != typeof(long) && type != typeof(ulong) &&
                type != typeof(float) && type != typeof(double))
                throw new global::System.NotSupportedException("Helpers support integer and floating-point value types.");
            if (value is float single && !float.IsFinite(single) || value is double number && !double.IsFinite(number))
                throw new global::System.ArgumentOutOfRangeException(nameof(value), "Use a finite floating-point value.");
            return value;
        }

        private static global::TrainerStudio.Core.AddressRecipe CheckRecipe(global::TrainerStudio.Core.AddressRecipe recipe)
        {
            if (recipe is null) throw new global::System.ArgumentNullException(nameof(recipe));
            if (recipe.Kind != global::TrainerStudio.Core.AddressKind.ModuleOffset &&
                recipe.Kind != global::TrainerStudio.Core.AddressKind.PointerChain &&
                recipe.Kind != global::TrainerStudio.Core.AddressKind.Pattern &&
                recipe.Kind != global::TrainerStudio.Core.AddressKind.PatternPointerChain)
                throw new global::System.ArgumentException("Helpers require a persistent module, pointer, or pattern recipe; session-only addresses are not supported.", nameof(recipe));
            if (global::System.String.IsNullOrWhiteSpace(recipe.Module) || recipe.Module.Length > 1024)
                throw new global::System.ArgumentException("The recipe needs a module name or path.", nameof(recipe));
            foreach (char character in recipe.Module)
                if (char.IsControl(character)) throw new global::System.ArgumentException("The module name contains a control character.", nameof(recipe));
            if (recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 32 ||
                recipe.Kind == global::TrainerStudio.Core.AddressKind.PointerChain && recipe.PointerOffsets.Count == 0)
                throw new global::System.ArgumentException("A pointer recipe needs 1–32 offsets.", nameof(recipe));
            if (recipe.Kind == global::TrainerStudio.Core.AddressKind.ModuleOffset && recipe.Offset < 0)
                throw new global::System.ArgumentException("A module offset must not be negative.", nameof(recipe));
            if (recipe.Pattern?.Length > 16384)
                throw new global::System.ArgumentException("The byte pattern is too long.", nameof(recipe));
            if (recipe.PatternRelative32 && recipe.Kind != global::TrainerStudio.Core.AddressKind.PatternPointerChain)
                throw new global::System.ArgumentException("Relative addressing requires a pattern pointer recipe.", nameof(recipe));
            if (recipe.Kind == global::TrainerStudio.Core.AddressKind.PatternPointerChain && recipe.PointerOffsets.Count == 0 && !recipe.PatternRelative32)
                throw new global::System.ArgumentException("A pattern pointer recipe needs offsets or a relative address.", nameof(recipe));
            if (recipe.Kind == global::TrainerStudio.Core.AddressKind.Pattern || recipe.Kind == global::TrainerStudio.Core.AddressKind.PatternPointerChain)
            {
                string[] parts = (recipe.Pattern ?? "").Split(' ', global::System.StringSplitOptions.RemoveEmptyEntries | global::System.StringSplitOptions.TrimEntries);
                if (parts.Length < 1 || parts.Length > 4096) throw new global::System.ArgumentException("Use a byte pattern with 1–4096 bytes.", nameof(recipe));
                bool concrete = false;
                foreach (string part in parts)
                {
                    if (part == "?" || part == "??") continue;
                    if (part.Length != 2 || !global::System.Uri.IsHexDigit(part[0]) || !global::System.Uri.IsHexDigit(part[1]))
                        throw new global::System.ArgumentException("The byte pattern contains an invalid byte.", nameof(recipe));
                    concrete = true;
                }
                if (!concrete) throw new global::System.ArgumentException("The byte pattern needs at least one concrete byte.", nameof(recipe));
            }
            return recipe with { Address = 0, SessionId = null, PointerOffsets = new global::System.Collections.Generic.List<long>(recipe.PointerOffsets) };
        }

        private void LogGeneric<T>(ulong address, T value) where T : struct =>
            _api.Log("Value at 0x" + address.ToString("X", global::System.Globalization.CultureInfo.InvariantCulture) + ": " +
                global::System.Convert.ToString(value, global::System.Globalization.CultureInfo.InvariantCulture));
    """);

    private static void AppendField(StringBuilder source, TrainerHelperDefinition definition, TrainerHelperField field)
    {
        if (field.Managed is not null) { AppendManagedField(source, definition, field); return; }
        string name = field.Name, type = TypeName(field.ValueKind);
        string minimum = field.Minimum?.Trim() ?? "", maximum = field.Maximum?.Trim() ?? "";
        string keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{definition.Id:N}.{field.Id:N}")))[..56].ToLowerInvariant();
        // Script observations accept at most 64 characters. Include both identities
        // in a stable 224-bit digest instead of concatenating their full GUID text.
        string label = Literal(name), key = Literal("helper." + keyHash), subject = Literal(definition.ClassName);
        source.AppendLine();
        source.AppendLine($"    private static global::TrainerStudio.Core.AddressRecipe Recipe{name}() => {RecipeLiteral(field.Recipe)};");
        source.AppendLine($"    private ulong Resolve{name}() {{ _api.Cancellation.ThrowIfCancellationRequested(); return _api.Resolve(Recipe{name}()); }}");
        source.AppendLine($"    private static {type} Validate{name}({type} value)");
        source.AppendLine("    {");
        if (field.ValueKind is ValueKind.Float32 or ValueKind.Float64)
            source.AppendLine($"        if (!{type}.IsFinite(value)) throw new global::System.ArgumentOutOfRangeException(nameof(value), {Literal(name + " must be finite.")});");
        if (minimum.Length != 0)
            source.AppendLine($"        if (value < {ValueLiteral(field.ValueKind, minimum)}) throw new global::System.ArgumentOutOfRangeException(nameof(value), {Literal(name + " is below the configured minimum.")});");
        if (maximum.Length != 0)
            source.AppendLine($"        if (value > {ValueLiteral(field.ValueKind, maximum)}) throw new global::System.ArgumentOutOfRangeException(nameof(value), {Literal(name + " is above the configured maximum.")});");
        source.AppendLine("        return value;");
        source.AppendLine("    }");
        source.AppendLine($"    private {type} ReadAt{name}(ulong address) {{ _api.Cancellation.ThrowIfCancellationRequested(); return Validate{name}(_api.Read<{type}>(address)); }}");
        source.AppendLine($"    private void Report{name}({type} value)");
        source.AppendLine("    {");
        source.AppendLine("        string text = value.ToString(global::System.Globalization.CultureInfo.InvariantCulture);");
        source.AppendLine($"        _api.ReportState({key}, {label}, text, {subject});");
        source.AppendLine($"        _api.Log({Literal(name + ": ")} + text);");
        source.AppendLine("    }");
        source.AppendLine($"    private {type} WriteAt{name}(ulong address, {type} value, bool report = true)");
        source.AppendLine("    {");
        source.AppendLine($"        Validate{name}(value);");
        source.AppendLine("        _api.Cancellation.ThrowIfCancellationRequested();");
        source.AppendLine($"        _api.Write<{type}>(address, value);");
        source.AppendLine($"        var actual = ReadAt{name}(address);");
        source.AppendLine($"        if (!global::System.Collections.Generic.EqualityComparer<{type}>.Default.Equals(actual, value)) throw new global::System.InvalidOperationException({Literal(name + " read-back did not match the requested value. Inspect before retrying; the game may have changed it.")});");
        source.AppendLine($"        if (report) Report{name}(actual);");
        source.AppendLine("        return actual;");
        source.AppendLine("    }");
        source.AppendLine($"    /// <summary>Resolves, reads, validates, and reports {name}.</summary>");
        source.AppendLine($"    public {type} Read{name}() {{ var value = ReadAt{name}(Resolve{name}()); Report{name}(value); return value; }}");
        source.AppendLine($"    /// <summary>Sets {name} and verifies the value read back from the same resolved address.</summary>");
        source.AppendLine($"    public {type} Set{name}({type} value)");
        source.AppendLine("    {");
        source.AppendLine($"        Validate{name}(value); var address = Resolve{name}(); ReadAt{name}(address); return WriteAt{name}(address, value);");
        source.AppendLine("    }");
        source.AppendLine($"    /// <summary>Adds an amount to {name}, checking overflow and configured bounds before writing.</summary>");
        source.AppendLine($"    public {type} Add{name}({type} amount)");
        source.AppendLine("    {");
        if (field.ValueKind is ValueKind.Float32 or ValueKind.Float64)
            source.AppendLine($"        if (!{type}.IsFinite(amount)) throw new global::System.ArgumentOutOfRangeException(nameof(amount));");
        source.AppendLine($"        var address = Resolve{name}(); var before = ReadAt{name}(address); var after = checked(({type})(before + amount));");
        source.AppendLine($"        return WriteAt{name}(address, Validate{name}(after));");
        source.AppendLine("    }");
        source.AppendLine($"    /// <summary>Switches {name} between two known values; any other current value is rejected.</summary>");
        source.AppendLine($"    public {type} Toggle{name}({type} offValue, {type} onValue)");
        source.AppendLine("    {");
        source.AppendLine($"        Validate{name}(offValue); Validate{name}(onValue);");
        source.AppendLine($"        if (global::System.Collections.Generic.EqualityComparer<{type}>.Default.Equals(offValue, onValue)) throw new global::System.ArgumentException(\"Choose two different toggle values.\");");
        source.AppendLine($"        var address = Resolve{name}(); var before = ReadAt{name}(address);");
        source.AppendLine($"        if (global::System.Collections.Generic.EqualityComparer<{type}>.Default.Equals(before, offValue)) return WriteAt{name}(address, onValue);");
        source.AppendLine($"        if (global::System.Collections.Generic.EqualityComparer<{type}>.Default.Equals(before, onValue)) return WriteAt{name}(address, offValue);");
        source.AppendLine($"        throw new global::System.InvalidOperationException({Literal(name + " is neither configured toggle value. Inspect it before changing it.")});");
        source.AppendLine("    }");
        source.AppendLine($"    /// <summary>Repeatedly re-resolves and sets {name} until cancellation or the script deadline. Stopping leaves the last value in place.</summary>");
        source.AppendLine($"    public async global::System.Threading.Tasks.Task Freeze{name}({type} value, int intervalMs = 100)");
        source.AppendLine("    {");
        source.AppendLine($"        Validate{name}(value);");
        source.AppendLine("        if (intervalMs < 30 || intervalMs > 60000) throw new global::System.ArgumentOutOfRangeException(nameof(intervalMs), \"Use an interval between 30 and 60000 milliseconds.\");");
        source.AppendLine("        bool report = true;");
        source.AppendLine("        while (true)");
        source.AppendLine("        {");
        source.AppendLine($"            var address = Resolve{name}(); ReadAt{name}(address); WriteAt{name}(address, value, report); report = false;");
        source.AppendLine("            await _api.Delay(intervalMs);");
        source.AppendLine("        }");
        source.AppendLine("    }");
    }

    private static void AppendManagedField(StringBuilder source, TrainerHelperDefinition definition, TrainerHelperField field)
    {
        var recipe = field.Managed!;
        string name = field.Name, type = recipe.IsBoolean ? "bool" : TypeName(field.ValueKind);
        string key = "helper." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{definition.Id:N}.{field.Id:N}")))[..56].ToLowerInvariant();
        source.AppendLine();
        source.AppendLine($"    private static global::TrainerStudio.Core.ManagedFieldRecipe Recipe{name}() => {ManagedRecipeLiteral(recipe)};");
        source.AppendLine($"    private {type} Apply{name}(global::TrainerStudio.Core.ManagedFieldOperation operation, string value = \"\", string alternate = \"\")");
        source.AppendLine("    {");
        source.AppendLine("        _api.Cancellation.ThrowIfCancellationRequested();");
        source.AppendLine($"        var result = _api.Managed(new global::TrainerStudio.Core.ManagedFieldRequest(Recipe{name}(), operation, value, alternate, {Literal(field.Minimum)}, {Literal(field.Maximum)}));");
        source.AppendLine("        _api.Cancellation.ThrowIfCancellationRequested();");
        source.AppendLine($"        _api.ReportState({Literal(key)}, {Literal(name)}, result.Value, {Literal(definition.ClassName)});");
        source.AppendLine($"        _api.Log({Literal(name + ": ")} + result.Value);");
        source.AppendLine($"        return ({type})global::System.Convert.ChangeType(result.Value, typeof({type}), global::System.Globalization.CultureInfo.InvariantCulture);");
        source.AppendLine("    }");
        source.AppendLine($"    /// <summary>Resolves the current {name} by managed metadata names, then reads it during a bounded pause.</summary>");
        source.AppendLine($"    public {type} Read{name}() => Apply{name}(global::TrainerStudio.Core.ManagedFieldOperation.Read);");
        if (recipe.IsReadOnly) return;
        source.AppendLine($"    /// <summary>Resolves, sets, and checks {name} in one managed operation without retaining an object address.</summary>");
        source.AppendLine($"    public {type} Set{name}({type} value) => Apply{name}(global::TrainerStudio.Core.ManagedFieldOperation.Set, global::System.Convert.ToString(value, global::System.Globalization.CultureInfo.InvariantCulture)!);");
        if (!recipe.IsBoolean)
            source.AppendLine($"    public {type} Add{name}({type} amount) => Apply{name}(global::TrainerStudio.Core.ManagedFieldOperation.Add, global::System.Convert.ToString(amount, global::System.Globalization.CultureInfo.InvariantCulture)!);");
        source.AppendLine($"    public {type} Toggle{name}({type} first, {type} second) => Apply{name}(global::TrainerStudio.Core.ManagedFieldOperation.Toggle, global::System.Convert.ToString(first, global::System.Globalization.CultureInfo.InvariantCulture)!, global::System.Convert.ToString(second, global::System.Globalization.CultureInfo.InvariantCulture)!);");
    }

    public static string GenerateScript(TrainerHelperDefinition definition, TrainerHelperAction action = TrainerHelperAction.InspectAll,
        Guid? fieldId = null, string value = "", string alternateValue = "", int intervalMs = 100)
    {
        string source = GenerateSource(definition);
        string script = "// Generated helper source is included below for portable Launcher controls.\n" +
            ScriptInvocation(definition, action, fieldId, value, alternateValue, intervalMs) + "\n" + source;
        if (script.Length > MaximumScriptLength) throw new ArgumentException("The generated script exceeds the script size limit.");
        return script;
    }

    private static string ScriptInvocation(TrainerHelperDefinition definition, TrainerHelperAction action, Guid? fieldId, string value, string alternateValue, int intervalMs)
    {
        if (RustPlannerClient.Enabled) return RustPlannerClient.Invoke(new { Operation = "recipeInvocation", Definition = definition, Action = action, FieldId = fieldId, Value = value, AlternateValue = alternateValue, IntervalMs = intervalMs })["invocation"]!.GetValue<string>();
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        string prefix = $"Cancellation.ThrowIfCancellationRequested();\nvar trainer = new {definition.ClassName}(Api);\n";
        if (action == TrainerHelperAction.InspectAll) return prefix + "trainer.InspectAll();\n";
        var field = definition.Fields.SingleOrDefault(f => f.Id == fieldId) ?? throw new ArgumentException("Choose a helper value for this action.");
        if (field.Managed is { } managed)
        {
            if (action == TrainerHelperAction.Freeze) throw new ArgumentException("Managed fields support Read, Set, Add, and Toggle. Repeated whole-game pauses are not used for Freeze.");
            var operation = action switch { TrainerHelperAction.Read => ManagedFieldOperation.Read, TrainerHelperAction.Set => ManagedFieldOperation.Set,
                TrainerHelperAction.Add => ManagedFieldOperation.Add, TrainerHelperAction.Toggle => ManagedFieldOperation.Toggle, _ => throw new ArgumentOutOfRangeException(nameof(action)) };
            var request = new ManagedFieldRequest(managed, operation, value, alternateValue, field.Minimum, field.Maximum);
            ManagedFieldValidation.Validate(request);
            if (operation is ManagedFieldOperation.Set or ManagedFieldOperation.Toggle) ManagedFieldValidation.CheckBounds(request, value);
            if (operation == ManagedFieldOperation.Toggle) ManagedFieldValidation.CheckBounds(request, alternateValue);
        }
        string call = action switch
        {
            TrainerHelperAction.Read => $"trainer.Read{field.Name}();",
            TrainerHelperAction.Set => $"trainer.Set{field.Name}({FieldLiteral(field, value)});",
            TrainerHelperAction.Add => $"trainer.Add{field.Name}({ValueLiteral(field.ValueKind, value)});",
            TrainerHelperAction.Toggle => $"trainer.Toggle{field.Name}({FieldLiteral(field, value)}, {FieldLiteral(field, alternateValue)});",
            TrainerHelperAction.Freeze => intervalMs is < 30 or > 60_000 ? throw new ArgumentOutOfRangeException(nameof(intervalMs), "Use an interval between 30 and 60000 milliseconds.") : $"await trainer.Freeze{field.Name}({FieldLiteral(field, value)}, {intervalMs.ToString(CultureInfo.InvariantCulture)});",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (action == TrainerHelperAction.Toggle && (field.Managed is { } toggleManaged ? ManagedFieldValidation.Compare(toggleManaged, value, alternateValue) : Compare(field.ValueKind, value, alternateValue)) == 0)
            throw new ArgumentException("Choose two different toggle values.");
        return prefix + (action == TrainerHelperAction.Freeze ? "// Runs until Stop or the script deadline (30 seconds by default).\n" : "") + call + "\n";
    }

    /// <summary>Captures the exact generated action and the values it uses for update revalidation.</summary>
    public static TrainerControl GenerateControl(TrainerHelperDefinition definition, TrainerHelperAction action = TrainerHelperAction.InspectAll,
        Guid? fieldId = null, string value = "", string alternateValue = "", int intervalMs = 100, string? name = null)
    {
        var control = new TrainerControl
        {
            Name = name ?? (action == TrainerHelperAction.InspectAll ? definition.ClassName + " · Inspect all" : action + " " + definition.Fields.Single(f => f.Id == fieldId).Name),
            Kind = ControlKind.Script,
            Script = GenerateScript(definition, action, fieldId, value, alternateValue, intervalMs)
        };
        control.UpdateCompatibility = TrainerCompatibility.Create(control,
            action == TrainerHelperAction.InspectAll ? definition.Fields : definition.Fields.Where(field => field.Id == fieldId));
        return control;
    }

    public static Task<TrainerHelperBuild> BuildDllAsync(TrainerHelperDefinition definition, string destinationFolder,
        CancellationToken cancellationToken = default, bool projectReference = false)
    {
        // Snapshot editable state before background compilation so a concurrent UI edit
        // cannot make the emitted files disagree with each other.
        string source = GenerateSource(definition);
        string definitionJson = JsonSerializer.Serialize(definition, JsonDefaults.Options);
        string className = definition.ClassName;
        string example = ScriptInvocation(definition, TrainerHelperAction.InspectAll, null, "", "", 100);
        string destination = Path.GetFullPath(destinationFolder);
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..12].ToLowerInvariant();
            string assemblyName = className + ".Generated." + hash;
            bool rust = RustHelperEmitter.Enabled;
            byte[] assembly, symbols, documentation, mappedSource;
            string basename = rust ? assemblyName : className;
            if (rust)
            {
                var snapshot = JsonSerializer.Deserialize<TrainerHelperDefinition>(definitionJson, JsonDefaults.Options)!;
                var schema = RustRecipeHelperPlan.Create(assemblyName, [snapshot], includeGenericMethods: true);
                var emitted = await RustHelperEmitter.EmitPlanAsync(schema, assemblyName, source, cancellationToken);
                assembly = emitted.Image; symbols = emitted.Symbols; mappedSource = emitted.Listing;
                documentation = RustHelperDocumentation.Extract(source, assemblyName, cancellationToken);
            }
            else
            {
                var referencePaths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Append(typeof(ITrainerScriptApi).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
                var references = referencePaths.Select(path => MetadataReference.CreateFromFile(path)).ToArray();
                string documentName = className + ".cs";
                var sourceText = Microsoft.CodeAnalysis.Text.SourceText.From(source, new UTF8Encoding(false));
                var compilation = CSharpCompilation.Create(assemblyName,
                    [CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(LanguageVersion.Latest), documentName, cancellationToken)],
                    references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, deterministic: true));
                using var pe = new MemoryStream(); using var xml = new MemoryStream(); using var pdb = new MemoryStream();
                var result = compilation.Emit(pe, pdb, xmlDocumentationStream: xml,
                    options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb, pdbFilePath: className + ".pdb"),
                    embeddedTexts: [EmbeddedText.FromSource(documentName, sourceText)], cancellationToken: cancellationToken);
                if (!result.Success) throw new InvalidOperationException("Helper compilation failed: " + string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
                assembly = pe.ToArray(); symbols = pdb.ToArray(); documentation = xml.ToArray(); mappedSource = Encoding.UTF8.GetBytes(source);
            }
            cancellationToken.ThrowIfCancellationRequested();
            string directory = Path.Combine(destination, className + "-" + hash + "-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(directory)) throw new IOException("The helper output folder already exists. Build again.");
            Directory.CreateDirectory(directory);
            string dllPath = Path.Combine(directory, basename + ".dll"), sourcePath = Path.Combine(directory, basename + (rust ? ".il" : ".cs")),
                xmlPath = Path.Combine(directory, basename + ".xml"), examplePath = Path.Combine(directory, "Example.csx"), pdbPath = Path.Combine(directory, basename + ".pdb");
            var build = new TrainerHelperBuild(directory, dllPath, sourcePath, examplePath, xmlPath, pdbPath)
                { ReferenceSourcePath = rust ? Path.Combine(directory, className + ".cs") : null };
            try
            {
                await File.WriteAllBytesAsync(dllPath, assembly, cancellationToken);
                await File.WriteAllBytesAsync(pdbPath, symbols, cancellationToken);
                await File.WriteAllBytesAsync(xmlPath, documentation, cancellationToken);
                await File.WriteAllBytesAsync(sourcePath, mappedSource, cancellationToken);
                if (build.ReferenceSourcePath is { } referenceSource) await File.WriteAllTextAsync(referenceSource, source, new UTF8Encoding(false), cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(directory, "helper.json"), definitionJson, new UTF8Encoding(false), cancellationToken);
                string reference = projectReference ? HelperArtifactStore.ReferencePrefix + Convert.ToHexStringLower(SHA256.HashData(assembly)) : dllPath.Replace('\\', '/');
                await File.WriteAllTextAsync(examplePath, "#r " + Literal(reference) + "\n" + example, new UTF8Encoding(false), cancellationToken);
                return build;
            }
            catch { build.Discard(); throw; }
        }, cancellationToken);
    }

    public static string TypeName(ValueKind kind) => kind switch
    {
        ValueKind.Int8 => "sbyte", ValueKind.UInt8 => "byte", ValueKind.Int16 => "short", ValueKind.UInt16 => "ushort",
        ValueKind.Int32 => "int", ValueKind.UInt32 => "uint", ValueKind.Int64 => "long", ValueKind.UInt64 => "ulong",
        ValueKind.Float32 => "float", ValueKind.Float64 => "double", _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string RecipeLiteral(AddressRecipe recipe) =>
        "new global::TrainerStudio.Core.AddressRecipe { Kind = global::TrainerStudio.Core.AddressKind." + recipe.Kind +
        ", Module = " + Literal(recipe.Module) + ", Offset = " + LongLiteral(recipe.Offset) +
        ", PointerOffsets = new global::System.Collections.Generic.List<long> { " + string.Join(", ", recipe.PointerOffsets.Select(LongLiteral)) +
        " }, Pattern = " + Literal(recipe.Pattern ?? "") + ", PatternOffset = " + LongLiteral(recipe.PatternOffset) +
        ", PatternRelative32 = " + (recipe.PatternRelative32 ? "true" : "false") + " }";

    private static string ManagedRecipeLiteral(ManagedFieldRecipe recipe) =>
        "global::System.Text.Json.JsonSerializer.Deserialize<global::TrainerStudio.Core.ManagedFieldRecipe>(" +
        Literal(JsonSerializer.Serialize(recipe, JsonDefaults.Options)) + ", global::TrainerStudio.Core.JsonDefaults.Options)!";

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);
    private static string LongLiteral(long value) => value == long.MinValue ? "global::System.Int64.MinValue" : value.ToString(CultureInfo.InvariantCulture) + "L";

    private static string FieldLiteral(TrainerHelperField field, string value)
    {
        if (field.Managed is { IsBoolean: true } boolean) return ManagedFieldValidation.NormalizeValue(boolean, value);
        string literal = ValueLiteral(field.ValueKind, value);
        if (!string.IsNullOrWhiteSpace(field.Minimum) && Compare(field.ValueKind, value, field.Minimum) < 0 ||
            !string.IsNullOrWhiteSpace(field.Maximum) && Compare(field.ValueKind, value, field.Maximum) > 0)
            throw new ArgumentOutOfRangeException(nameof(value), $"'{field.Name}' is outside its configured bounds.");
        return literal;
    }

    private static int Compare(ValueKind kind, string left, string right) => kind switch
    {
        ValueKind.Float32 => float.Parse(left, CultureInfo.InvariantCulture).CompareTo(float.Parse(right, CultureInfo.InvariantCulture)),
        ValueKind.Float64 => double.Parse(left, CultureInfo.InvariantCulture).CompareTo(double.Parse(right, CultureInfo.InvariantCulture)),
        _ => decimal.Parse(left, CultureInfo.InvariantCulture).CompareTo(decimal.Parse(right, CultureInfo.InvariantCulture))
    };

    private static string ValueLiteral(ValueKind kind, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100) throw new ArgumentException("Enter a numeric value.");
        try
        {
            var culture = CultureInfo.InvariantCulture;
            return kind switch
            {
                ValueKind.Int8 => "(sbyte)" + sbyte.Parse(value, NumberStyles.Integer, culture).ToString(culture),
                ValueKind.UInt8 => "(byte)" + byte.Parse(value, NumberStyles.Integer, culture).ToString(culture),
                ValueKind.Int16 => "(short)" + short.Parse(value, NumberStyles.Integer, culture).ToString(culture),
                ValueKind.UInt16 => "(ushort)" + ushort.Parse(value, NumberStyles.Integer, culture).ToString(culture),
                ValueKind.Int32 => int.Parse(value, NumberStyles.Integer, culture).ToString(culture),
                ValueKind.UInt32 => uint.Parse(value, NumberStyles.Integer, culture).ToString(culture) + "U",
                ValueKind.Int64 => LongLiteral(long.Parse(value, NumberStyles.Integer, culture)),
                ValueKind.UInt64 => ulong.Parse(value, NumberStyles.Integer, culture).ToString(culture) + "UL",
                ValueKind.Float32 => FloatLiteral(float.Parse(value, NumberStyles.Float, culture)),
                ValueKind.Float64 => DoubleLiteral(double.Parse(value, NumberStyles.Float, culture)),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        { throw new ArgumentException($"'{value}' is not a valid {TypeName(kind)} value.", nameof(value), ex); }
    }

    private static string FloatLiteral(float value) => float.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) + "F" : throw new ArgumentException("Use a finite floating-point value.");
    private static string DoubleLiteral(double value) => double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) + "D" : throw new ArgumentException("Use a finite floating-point value.");
}
