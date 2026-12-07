using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Retains authoring summaries from reference source without compiling that source.</summary>
internal static class RustHelperDocumentation
{
    public static byte[] Extract(string source, string assemblyName, CancellationToken cancellation)
    {
        var syntax = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse), cancellationToken: cancellation).GetRoot(cancellation);
        var declarations = syntax.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToArray();
        var known = declarations.GroupBy(type => type.Identifier.ValueText, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => TypeName(group.Single()), StringComparer.Ordinal);
        var values = declarations.Where(type => type is StructDeclarationSyntax or EnumDeclarationSyntax || type is RecordDeclarationSyntax record && record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword))
            .Select(type => type.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        foreach (var type in typeof(ITrainerScriptApi).Assembly.GetExportedTypes())
        {
            string shortName = type.Name.Split('`')[0];
            known.TryAdd(shortName, (type.FullName ?? type.Name).Replace('+', '.'));
            if (type.IsValueType) values.Add(shortName);
        }
        var members = new XElement("members");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaration in syntax.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            cancellation.ThrowIfCancellationRequested();
            string comment = string.Join('\n', declaration.GetLeadingTrivia().ToFullString().Split('\n')
                .Select(line => line.TrimStart()).Where(line => line.StartsWith("///", StringComparison.Ordinal)).Select(line => line[3..]));
            if (string.IsNullOrWhiteSpace(comment)) continue;
            string? id = Identity(declaration);
            if (id is null || !ids.Add(id)) continue;
            var parsed = XElement.Parse("<member name=\"" + System.Security.SecurityElement.Escape(id) + "\">" + comment + "</member>", LoadOptions.PreserveWhitespace);
            members.Add(parsed);
        }
        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("doc", new XElement("assembly", new XElement("name", assemblyName)), members));
        return new UTF8Encoding(false).GetBytes(document.Declaration + "\n" + document.ToString(SaveOptions.DisableFormatting));

        string? Identity(MemberDeclarationSyntax member)
        {
            if (member is BaseTypeDeclarationSyntax type) return "T:" + TypeName(type);
            var owner = member.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
            if (owner is null) return null;
            string prefix = TypeName(owner) + ".";
            return member switch
            {
                PropertyDeclarationSyntax property => "P:" + prefix + property.Identifier.ValueText,
                IndexerDeclarationSyntax indexer => "P:" + prefix + "Item" + Parameters(indexer.ParameterList.Parameters, member),
                MethodDeclarationSyntax method => "M:" + prefix + method.Identifier.ValueText + (method.TypeParameterList is { Parameters.Count: > 0 } generic ? "``" + generic.Parameters.Count : "") + Parameters(method.ParameterList.Parameters, member),
                ConstructorDeclarationSyntax constructor => "M:" + prefix + (constructor.Modifiers.Any(SyntaxKind.StaticKeyword) ? "#cctor" : "#ctor") + Parameters(constructor.ParameterList.Parameters, member),
                FieldDeclarationSyntax field when field.Declaration.Variables.Count == 1 => "F:" + prefix + field.Declaration.Variables[0].Identifier.ValueText,
                EventDeclarationSyntax eventMember => "E:" + prefix + eventMember.Identifier.ValueText,
                _ => null
            };
        }
        string Parameters(SeparatedSyntaxList<ParameterSyntax> parameters, MemberDeclarationSyntax owner) => parameters.Count == 0 ? "" :
            "(" + string.Join(",", parameters.Select(parameter => Signature(parameter.Type!, owner) + (parameter.Modifiers.Any(token => token.IsKind(SyntaxKind.OutKeyword) || token.IsKind(SyntaxKind.RefKeyword) || token.IsKind(SyntaxKind.InKeyword)) ? "@" : ""))) + ")";
        string Signature(TypeSyntax type, MemberDeclarationSyntax owner)
        {
            if (type is NullableTypeSyntax nullable)
            {
                string element = Signature(nullable.ElementType, owner);
                bool valueType = nullable.ElementType is PredefinedTypeSyntax primitive && primitive.Keyword.Kind() is not (SyntaxKind.StringKeyword or SyntaxKind.ObjectKeyword) || values.Contains(nullable.ElementType.ToString());
                return valueType ? "System.Nullable{" + element + "}" : element;
            }
            if (type is ArrayTypeSyntax array)
                return Signature(array.ElementType, owner) + string.Concat(array.RankSpecifiers.Select(rank => rank.Rank == 1 ? "[]" : "[" + string.Join(",", Enumerable.Repeat("0:", rank.Rank)) + "]"));
            if (type is PointerTypeSyntax pointer) return Signature(pointer.ElementType, owner) + "*";
            if (type is GenericNameSyntax generic)
            {
                string name = Resolve(generic.Identifier.ValueText, owner).Split('`')[0];
                return name + "{" + string.Join(",", generic.TypeArgumentList.Arguments.Select(argument => Signature(argument, owner))) + "}";
            }
            if (type is QualifiedNameSyntax qualified) return Signature(qualified.Left, owner) + "." +
                (qualified.Right is GenericNameSyntax right ? right.Identifier.ValueText + "{" + string.Join(",", right.TypeArgumentList.Arguments.Select(argument => Signature(argument, owner))) + "}" : qualified.Right.Identifier.ValueText);
            if (type is AliasQualifiedNameSyntax alias) return Signature(alias.Name, owner);
            return Resolve(type.ToString(), owner);
        }
        string Resolve(string name, MemberDeclarationSyntax owner)
        {
            if (owner is MethodDeclarationSyntax method && method.TypeParameterList is { } methodGeneric)
                for (int i = 0; i < methodGeneric.Parameters.Count; i++) if (methodGeneric.Parameters[i].Identifier.ValueText == name) return "``" + i;
            foreach (var parent in owner.AncestorsAndSelf().OfType<TypeDeclarationSyntax>())
                if (parent.TypeParameterList is { } typeGeneric)
                    for (int i = 0; i < typeGeneric.Parameters.Count; i++) if (typeGeneric.Parameters[i].Identifier.ValueText == name) return "`" + i;
            if (known.TryGetValue(name, out string? found)) return found;
            return name switch
            {
                "bool" => "System.Boolean", "byte" => "System.Byte", "sbyte" => "System.SByte", "short" => "System.Int16", "ushort" => "System.UInt16",
                "int" => "System.Int32", "uint" => "System.UInt32", "long" => "System.Int64", "ulong" => "System.UInt64", "float" => "System.Single",
                "double" => "System.Double", "decimal" => "System.Decimal", "string" => "System.String", "object" => "System.Object", "char" => "System.Char",
                "void" => "System.Void", "nint" => "System.IntPtr", "nuint" => "System.UIntPtr", "Task" => "System.Threading.Tasks.Task",
                "List" or "IReadOnlyList" or "IEnumerable" or "IReadOnlyDictionary" or "Dictionary" => "System.Collections.Generic." + name,
                "Func" or "Action" => "System." + name, _ => name.TrimStart('@')
            };
        }
        static string TypeName(BaseTypeDeclarationSyntax type)
        {
            string name = type.Identifier.ValueText + (type is TypeDeclarationSyntax { TypeParameterList.Parameters.Count: > 0 } generic ? "`" + generic.TypeParameterList.Parameters.Count : "");
            if (type.Parent is BaseTypeDeclarationSyntax parent) return TypeName(parent) + "." + name;
            var names = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(space => space.Name.ToString());
            return string.Join(".", names.Append(name));
        }
    }
}
