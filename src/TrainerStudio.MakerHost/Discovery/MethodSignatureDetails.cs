using TrainerStudio.App.Services;

namespace TrainerStudio.MakerHost;

public sealed record MethodParameterDetail(string? Name, string? Type, string? Modifier, string? DefaultValue, bool Optional);

public sealed record MethodSignatureDetails(IReadOnlyList<MethodParameterDetail>? Parameters, string? ReturnType)
{
    private const int MaximumSignatureLength = 8192, MaximumNesting = 32;
    private static readonly MethodSignatureDetails Unknown = new(null, null);

    public static MethodSignatureDetails FromManaged(ManagedCatalogMethod method)
    {
        string? returns = RecordedText(method.ReturnType);
        if (method.ParameterTypes.Count > ManagedCatalogMethod.MaximumDetailedParameters) return new(null, returns);
        var parameters = new MethodParameterDetail[method.ParameterTypes.Count];
        for (int i = 0; i < parameters.Length; i++)
        {
            string? name = i < method.ParameterNames.Count ? RecordedText(method.ParameterNames[i]) : null;
            var metadata = i < method.ParameterMetadata?.Count ? method.ParameterMetadata![i] : null;
            parameters[i] = Parameter(name, RecordedText(method.ParameterTypes[i]), metadata?.Modifier, metadata?.DefaultValue, metadata?.Optional == true);
        }
        return new(parameters, returns);
    }

    public static MethodSignatureDetails FromCSharpSignature(string signature, string methodName) => FromText(signature, methodName, godot: false);
    public static MethodSignatureDetails FromGodotSignature(string signature, string methodName) => FromText(signature, methodName, godot: true);

    private static MethodSignatureDetails FromText(string signature, string methodName, bool godot)
    {
        if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrWhiteSpace(methodName) || signature.Length > MaximumSignatureLength) return Unknown;
        int nameStart = signature.IndexOf(methodName, StringComparison.Ordinal);
        while (nameStart >= 0)
        {
            int open = AfterMethodName(signature, nameStart + methodName.Length);
            if ((nameStart == 0 || !IdentifierPart(signature[nameStart - 1])) && open < signature.Length && signature[open] == '(' &&
                TryReadArguments(signature, open, godot, out var arguments, out int end))
            {
                string suffix = signature[(end + 1)..].Trim().TrimEnd(';').TrimEnd();
                string? returns;
                if (godot && suffix.StartsWith("->", StringComparison.Ordinal))
                {
                    returns = suffix[2..].Trim();
                    if (!IsTypeText(returns)) return Unknown;
                }
                else
                {
                    if (suffix.Length != 0) return Unknown;
                    returns = godot ? null : ReadReturnType(signature[..nameStart]);
                }
                var parameters = new MethodParameterDetail[arguments.Count];
                for (int i = 0; i < arguments.Count; i++)
                {
                    if (ReadArgument(arguments[i], godot) is not { } detail) return new(null, returns);
                    parameters[i] = detail;
                }
                return new(parameters, returns);
            }
            nameStart = signature.IndexOf(methodName, nameStart + methodName.Length, StringComparison.Ordinal);
        }
        return Unknown;
    }

    private static int AfterMethodName(string signature, int pos)
    {
        while (pos < signature.Length && char.IsWhiteSpace(signature[pos])) pos++;
        if (pos < signature.Length && signature[pos] == '<')
        {
            int depth = 0;
            do
            {
                char c = signature[pos++];
                if (c == '<' && ++depth > MaximumNesting) return signature.Length;
                if (c == '>') depth--;
            } while (pos < signature.Length && depth != 0);
            while (pos < signature.Length && char.IsWhiteSpace(signature[pos])) pos++;
        }
        return pos;
    }

    // The saved CLR index also has types-only arguments, CLR generic arities and nested types.
    // Delimiters inside a type, string or default expression must not create additional arguments.
    private static bool TryReadArguments(string text, int open, bool godot, out List<string> args, out int end)
    {
        args = [];
        end = -1;
        Span<char> closers = stackalloc char[MaximumNesting];
        int depth = 0, start = open + 1;
        char quote = '\0';
        bool verbatim = false, inDefault = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (!verbatim && c == '\\') { i++; continue; }
                if (c == quote)
                {
                    if (verbatim && i + 1 < text.Length && text[i + 1] == quote) i++;
                    else quote = '\0';
                }
                continue;
            }
            if (c is '"' or '\'')
            {
                quote = c;
                verbatim = !godot && c == '"' && i > start && text[i - 1] == '@';
                continue;
            }
            if (depth == 0 && c is ',' or ')')
            {
                string argument = text[start..i].Trim();
                if (argument.Length == 0 && (c == ',' || args.Count != 0)) return false;
                if (argument.Length != 0)
                {
                    if (args.Count == ManagedCatalogMethod.MaximumDetailedParameters) return false;
                    args.Add(argument);
                }
                if (c == ')') { end = i; return true; }
                start = i + 1;
                inDefault = false;
                continue;
            }
            if (depth == 0 && c == '=') inDefault = true;
            char closer = c switch { '(' => ')', '[' => ']', '{' => '}', '<' when !godot && !inDefault => '>', _ => '\0' };
            if (closer != '\0')
            {
                if (depth == closers.Length) return false;
                closers[depth++] = closer;
            }
            else if (c is ')' or ']' or '}' || (c == '>' && !godot && !inDefault))
            {
                if (depth == 0 || closers[--depth] != c) return false;
            }
        }
        return false;
    }

    private static MethodParameterDetail? ReadArgument(string argument, bool godot)
    {
        int equals = argument.IndexOf('=');
        string declaration = (equals < 0 ? argument : argument[..equals]).Trim();
        string? defaultValue = equals < 0 ? null : argument[(equals + 1)..].Trim();
        if (declaration.Length == 0 || defaultValue?.Length == 0) return null;
        if (godot)
        {
            int colon = declaration.IndexOf(':');
            string name = (colon < 0 ? declaration : declaration[..colon]).Trim();
            string? type = colon < 0 ? null : declaration[(colon + 1)..].Trim();
            if (type == "" && equals >= 0 && declaration.EndsWith(':')) type = null; // Inferred :=
            if (!IsIdentifier(name) || (type != null && !IsTypeText(type))) return null;
            return new(name, type, null, defaultValue, equals >= 0);
        }

        string? modifier = null;
        foreach (string prefix in ParameterModifiers)
        {
            if (!declaration.StartsWith(prefix + " ", StringComparison.Ordinal)) continue;
            modifier = prefix;
            declaration = declaration[prefix.Length..].TrimStart();
            break;
        }
        int space = declaration.Length - 1;
        while (space >= 0 && !char.IsWhiteSpace(declaration[space])) space--;
        string? parameterName = null;
        if (space >= 0 && IsIdentifier(declaration[(space + 1)..]))
        {
            parameterName = declaration[(space + 1)..];
            declaration = declaration[..space].TrimEnd();
        }
        if (!IsTypeText(declaration) || declaration is "void" or "System.Void") return null;
        return Parameter(parameterName, declaration, modifier, defaultValue, equals >= 0);
    }

    private static MethodParameterDetail Parameter(string? name, string? type, string? modifier, string? value, bool optional)
    {
        if (type?.EndsWith('&') == true)
        {
            type = type[..^1].TrimEnd();
            modifier ??= "by reference"; // Without parameter flags, ref/in/out cannot be distinguished.
        }
        return new(name, type, modifier, value, optional);
    }

    private static string? ReadReturnType(string prefix)
    {
        prefix = prefix.Trim().TrimEnd('@');
        if (prefix.EndsWith('.')) // A generated signature can use game.Player.Method or a cast receiver.
        {
            int depth = 0, pos = prefix.Length - 1;
            for (; pos >= 0; pos--)
            {
                char c = prefix[pos];
                if (c is ')' or '>' or ']') depth++;
                else if (c is '(' or '<' or '[') depth--;
                else if (depth == 0 && char.IsWhiteSpace(c)) break;
            }
            prefix = pos < 0 ? "" : prefix[..pos].TrimEnd();
        }
        while (prefix.IndexOf(' ') is > 0 and var space && MethodModifiers.Contains(prefix[..space]))
            prefix = prefix[(space + 1)..].TrimStart();
        return IsTypeText(prefix) ? prefix : null;
    }

    private static readonly string[] ParameterModifiers = ["ref readonly", "this ref", "this in", "ref", "out", "in", "params", "this"];
    private static readonly HashSet<string> MethodModifiers = new(StringComparer.Ordinal)
        { "public", "private", "protected", "internal", "static", "virtual", "override", "sealed", "abstract", "async", "unsafe", "new", "readonly", "extern", "partial" };

    private static bool IsTypeText(string text)
    {
        if (text.StartsWith("ref readonly ", StringComparison.Ordinal)) text = text[13..];
        else if (text.StartsWith("ref ", StringComparison.Ordinal)) text = text[4..];
        if (string.IsNullOrWhiteSpace(text) || !(IdentifierPart(text[0]) || text[0] is '(' or '!' or '@' or '<')) return false;
        Span<char> closers = stackalloc char[MaximumNesting];
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                int previous = i - 1;
                while (i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])) i++;
                if (depth == 0 && previous >= 0 && i + 1 < text.Length && IdentifierPart(text[previous]) && IdentifierPart(text[i + 1])) return false;
            }
            else if (c is '(' or '[' or '<')
            {
                if (depth == closers.Length) return false;
                closers[depth++] = c switch { '(' => ')', '[' => ']', _ => '>' };
            }
            else if (c is ')' or ']' or '>')
            {
                if (depth == 0 || closers[--depth] != c) return false;
            }
            else if (!IdentifierPart(c) && c is not ('@' or '.' or ':' or '+' or '\x60' or '*' or '!' or '?' or '&' or ',')) return false;
        }
        return depth == 0;
    }

    private static bool IsIdentifier(string name)
    {
        if (name.StartsWith('@')) name = name[1..];
        return name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(IdentifierPart);
    }
    private static bool IdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';
    private static string? RecordedText(string? value) => string.IsNullOrWhiteSpace(value) || value.Length > MaximumSignatureLength ? null : value;
}
