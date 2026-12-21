using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NativeBindings.Parser;

/// <summary>
/// A header requested by an <c>[Include]</c> attribute, optionally narrowed to named macros and preceded by the
/// headers it only compiles after.
/// </summary>
internal sealed record HeaderRequest(string Header, IReadOnlyList<string> Prerequisites, IReadOnlyList<string>? Macros)
{
    public string Key => Macros is null ? Header : Header + "?" + string.Join(' ', Macros);
}

/// <summary>
/// A call shape of a variadic function declared by a <c>[Variadic]</c> attribute: the C types of its variadic arguments,
/// optionally with parameter names, as written.
/// </summary>
internal sealed record VariadicRequest(string Function, IReadOnlyList<string> Arguments)
{
    /// <summary>The argument list as the manifest and the generator identify the call.</summary>
    public string ArgumentKey => string.Join(", ", Arguments);

    public string Key => Function + "(" + ArgumentKey + ")";
}

/// <summary>The headers and variadic call shapes requested by the project's sources.</summary>
internal sealed record BindingRequests(IReadOnlyList<HeaderRequest> Headers, IReadOnlyList<VariadicRequest> Variadics);

internal static class RequestCollector
{
    public static async Task<BindingRequests> CollectAsync(IEnumerable<string> sources, IEnumerable<string> symbols)
    {
        var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithPreprocessorSymbols(symbols);
        var requests = new SortedDictionary<string, HeaderRequest>(StringComparer.Ordinal);
        var variadics = new SortedDictionary<string, VariadicRequest>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var syntax = CSharpSyntaxTree.ParseText(await File.ReadAllTextAsync(source), options, source);
            foreach (var attribute in (await syntax.GetRootAsync()).DescendantNodes().OfType<AttributeSyntax>())
            {
                if (attribute.Parent?.Parent is not TypeDeclarationSyntax)
                    continue;
                var attributeName = attribute.Name.ToString().Split('.').Last();
                if (attributeName is "Variadic" or "VariadicAttribute")
                {
                    var variadic = Variadic(attribute);
                    variadics.TryAdd(variadic.Key, variadic);
                    continue;
                }
                if (attributeName is not ("Include" or "IncludeAttribute"))
                    continue;
                var arguments = attribute.ArgumentList?.Arguments ?? default;
                var header = arguments.FirstOrDefault() is { NameEquals: null, NameColon: null } first ? Literal(first.Expression) : null;
                if (header is null)
                    throw new NotSupportedException($"{Location(attribute)}: Include requires a string literal header path.");
                ValidatePath(header, attribute);

                IReadOnlyList<string> prerequisites = [];
                if (arguments.FirstOrDefault(argument => argument.NameEquals?.Name.Identifier.ValueText == "Prerequisites") is { } preceding)
                {
                    var paths = Elements(preceding.Expression)?.Select(Literal).ToArray();
                    if (paths is null || paths.Length == 0 || paths.Any(path => path is null))
                        throw new NotSupportedException($"{Location(attribute)}: Include.Prerequisites requires a non-empty array of literal header paths.");
                    foreach (var path in paths)
                        ValidatePath(path!, attribute);
                    prerequisites = paths.Select(path => path!).Distinct(StringComparer.Ordinal).ToArray();
                }

                IReadOnlyList<string>? macros = null;
                if (arguments.FirstOrDefault(argument => argument.NameEquals?.Name.Identifier.ValueText == "Macros") is { } named)
                {
                    var names = Elements(named.Expression)?.Select(Literal).ToArray();
                    if (names is null || names.Length == 0 || names.Any(name => name is null || !IsCIdentifier(name)))
                        throw new NotSupportedException($"{Location(attribute)}: Include.Macros requires a non-empty array of literal C identifiers.");
                    macros = names.Select(name => name!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                }
                var request = new HeaderRequest(header, prerequisites, macros);
                if (requests.TryGetValue(request.Key, out var existing))
                {
                    if (!existing.Prerequisites.SequenceEqual(prerequisites, StringComparer.Ordinal))
                        throw new InvalidOperationException($"{Location(attribute)}: Include requests of {header} disagree on their prerequisites.");
                    continue;
                }
                requests.Add(request.Key, request);
            }
        }
        return new BindingRequests(requests.Values.ToArray(), variadics.Values.ToArray());
    }

    // [Variadic("function", "type", ...)]: the types become the parameter list of a C prototype, so each must be one
    // complete parameter declaration that cannot end the prototype or start another declaration.
    private static VariadicRequest Variadic(AttributeSyntax attribute)
    {
        var positional = (attribute.ArgumentList?.Arguments ?? default).Where(argument => argument.NameEquals is null).ToArray();
        if (positional.Any(argument => argument.NameColon is not null))
            throw new NotSupportedException($"{Location(attribute)}: Variadic requires positional arguments.");
        var function = positional.FirstOrDefault() is { } first ? Literal(first.Expression) : null;
        if (function is null || !IsCIdentifier(function))
            throw new NotSupportedException($"{Location(attribute)}: Variadic requires the literal C identifier of a function.");
        var expressions = positional.Length == 2 && Elements(positional[1].Expression) is { } elements
            ? elements
            : positional.Skip(1).Select(argument => (ExpressionSyntax?)argument.Expression);
        var types = expressions.Select(Literal).ToArray();
        if (types.Any(type => type is null))
            throw new NotSupportedException($"{Location(attribute)}: Variadic argument types of {function} must be string literals.");
        foreach (var type in types)
            if (!IsParameterDeclaration(type!))
                throw new ArgumentException($"{Location(attribute)}: Invalid variadic argument type '{type}' of {function}. " +
                    "Write one C parameter declaration, such as \"int\" or \"const char *name\".");
        return new VariadicRequest(function, types.Select(type => type!).ToArray());
    }

    private static bool IsParameterDeclaration(string type)
    {
        if (type.Trim().Length == 0 || type.Contains("...", StringComparison.Ordinal) ||
            type.Any(character => character is ';' or '{' or '}' or '#' or '"' or '\'' or '\\' || char.IsControl(character)))
            return false;
        var depth = 0;
        foreach (var character in type)
        {
            depth += character is '(' or '[' ? 1 : character is ')' or ']' ? -1 : 0;
            if (depth < 0 || character == ',' && depth == 0)
                return false;
        }
        return depth == 0;
    }

    private static void ValidatePath(string header, AttributeSyntax attribute)
    {
        if (header.Length == 0 || header.StartsWith('/') || header.Split('/').Any(part => part is "" or "." or "..") ||
            header.Any(character => character is '\\' or '"' or '<' or '>' or '\r' or '\n' || char.IsControl(character)))
            throw new ArgumentException($"{Location(attribute)}: Invalid include path '{header}'. Use a relative path with '/' separators.");
    }

    private static string? Literal(ExpressionSyntax? expression) =>
        expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;

    private static IEnumerable<ExpressionSyntax?>? Elements(ExpressionSyntax expression) => expression switch
    {
        ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions,
        ImplicitArrayCreationExpressionSyntax creation => creation.Initializer.Expressions,
        CollectionExpressionSyntax collection => collection.Elements.Select(element => (element as ExpressionElementSyntax)?.Expression),
        _ => null
    };

    private static bool IsCIdentifier(string name) =>
        name.Length != 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static string Location(SyntaxNode node)
    {
        var span = node.GetLocation().GetLineSpan();
        return $"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1})";
    }
}
