using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;

namespace NativeBindings.Parser;

/// <summary>Extracts functions, constants, and types from the requested headers through libclang.</summary>
internal sealed unsafe class HeaderParser : IDisposable
{
    private const string MacroPrefix = "__nb_macro_";
    private const string VariadicPrefix = "__nb_variadic_";
    private readonly NativeTarget target;
    private readonly ExportCatalog exports;
    private readonly string workDirectory;
    private readonly nint index = LibClang.clang_createIndex(0, 0);
    private readonly Ownership ownership = new();
    private readonly List<MacroDefinition> macros = [];
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, HashSet<string>> includeGraph = new(PathComparer);
    private readonly Dictionary<string, string> resolvedHeaders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> functionFiles = new(StringComparer.Ordinal);
    private IReadOnlyList<VariadicRequest> variadics = [];
    private TypeModel types = null!;

    public HeaderParser(NativeTarget target, ExportCatalog exports, string workDirectory)
    {
        this.target = target;
        this.exports = exports;
        this.workDirectory = workDirectory;
        if (index == 0)
            throw new InvalidOperationException("libclang could not create an index.");
    }

    public string Triple { get; private set; } = "";
    public int PointerBits { get; private set; }
    public int LongBits { get; private set; }

    public XElement Parse(IReadOnlyList<HeaderRequest> requests, IReadOnlyList<VariadicRequest> variadicRequests)
    {
        variadics = variadicRequests;
        // Prerequisites precede the headers that depend on them, in the probe as in each request's own unit.
        var headers = new List<string>();
        foreach (var request in requests)
        {
            foreach (var header in request.Prerequisites.Append(request.Header))
                if (!headers.Contains(header, StringComparer.Ordinal))
                    headers.Add(header);
        }
        Probe(headers.ToArray(), requests.Where(request => request.Macros is null).Select(request => request.Header).ToHashSet(StringComparer.Ordinal));
        types = new TypeModel(target, LongBits, cursor => ownership.Owns(DeclarationFile(cursor)));
        var document = new XElement("bindings");
        foreach (var request in requests)
            document.Add(ParseRequest(request));
        document.Add(new XElement("types", types.Declarations));
        return document;
    }

    public void Dispose() => LibClang.clang_disposeIndex(index);

    // Only declaration requests claim their headers; a macro request leaves its header to the platform.
    private void Probe(string[] headers, HashSet<string> owning)
    {
        var source = new StringBuilder();
        foreach (var header in headers)
            source.Append("#include <").Append(header).Append(">\n");
        source.Append("static __auto_type __nb_probe_pointer = sizeof(void *);\nstatic __auto_type __nb_probe_long = sizeof(long);\n");
        var mainFile = Path.Combine(workDirectory, "probe.c");
        var unit = ParseUnit(mainFile, source.ToString(), LibClang.ParseDetailedPreprocessingRecord | LibClang.ParseSkipFunctionBodies,
            out var diagnostics);
        try
        {
            ThrowOnErrors(diagnostics, "the requested headers", _ => true);
            var info = LibClang.clang_getTranslationUnitTargetInfo(unit);
            try
            {
                Triple = LibClang.Text(LibClang.clang_TargetInfo_getTriple(info));
                PointerBits = LibClang.clang_TargetInfo_getPointerWidth(info);
            }
            finally
            {
                LibClang.clang_TargetInfo_dispose(info);
            }

            var mainIncludes = new List<(string File, bool System)>();
            var quotedIncludes = new List<(string Includer, string Included)>();
            foreach (var cursor in LibClang.Children(LibClang.clang_getTranslationUnitCursor(unit)))
            {
                switch (cursor.Kind)
                {
                    case CursorKind.InclusionDirective:
                    {
                        var includer = DeclarationFile(cursor);
                        var file = LibClang.clang_getIncludedFile(cursor);
                        var included = FileKey(LibClang.FileName(file));
                        if (included.Length == 0)
                            continue;
                        if (!includeGraph.TryGetValue(includer, out var edges))
                            includeGraph[includer] = edges = new HashSet<string>(PathComparer);
                        edges.Add(included);
                        if (IsSameFile(includer, mainFile))
                            mainIncludes.Add((included, LibClang.clang_Location_isInSystemHeader(LibClang.clang_getLocation(unit, file, 1, 1)) != 0));
                        else if (LibClang.Tokens(unit, cursor) is [_, _, var name, ..] && name.StartsWith('"'))
                            quotedIncludes.Add((includer, included));
                        break;
                    }
                    case CursorKind.MacroDefinition when LibClang.clang_Cursor_isMacroBuiltin(cursor) == 0:
                    {
                        var tokens = LibClang.Tokens(unit, cursor);
                        macros.Add(new MacroDefinition(LibClang.Spelling(cursor), DeclarationFile(cursor),
                            LibClang.clang_Cursor_isMacroFunctionLike(cursor) != 0, tokens.Length > 1, tokens is [_, var only] && only == tokens[0]));
                        break;
                    }
                    case CursorKind.FunctionDecl:
                    {
                        var name = LibClang.Spelling(cursor);
                        if (!functionFiles.TryGetValue(name, out var files))
                            functionFiles[name] = files = new HashSet<string>(PathComparer);
                        files.Add(DeclarationFile(cursor));
                        break;
                    }
                    case CursorKind.VarDecl when LibClang.Spelling(cursor) is "__nb_probe_pointer" or "__nb_probe_long":
                    {
                        var size = (int)EvaluateInteger(cursor);
                        if (LibClang.Spelling(cursor) == "__nb_probe_long")
                            LongBits = size * 8;
                        else if (size * 8 != PointerBits)
                            throw new InvalidOperationException($"libclang reports inconsistent pointer widths for {Triple}.");
                        break;
                    }
                }
            }
            if (mainIncludes.Count != headers.Length)
                throw new InvalidOperationException("libclang did not resolve every requested header.");
            if (target.ExpectedPointerBits != 0 && (PointerBits != target.ExpectedPointerBits || LongBits != target.ExpectedLongBits))
                throw new InvalidOperationException($"The compiler ABI of {Triple} (pointer {PointerBits}, long {LongBits} bits) disagrees with the native " +
                    $"profile (pointer {target.ExpectedPointerBits}, long {target.ExpectedLongBits} bits).");
            if (PointerBits != (target.IsBrowser || target.Architecture is "x86" or "arm" ? 32 : 64))
                throw new InvalidOperationException($"The compiler target {Triple} does not match runtime {target.Runtime}.");
            for (var header = 0; header < headers.Length; header++)
            {
                resolvedHeaders[headers[header]] = mainIncludes[header].File;
                if (owning.Contains(headers[header]))
                    ownership.AddRequest(headers[header], mainIncludes[header].File, mainIncludes[header].System, target.LibraryIncludeRoots);
            }
            ownership.AddQuotedIncludes(quotedIncludes);
            foreach (var file in LibClang.Inclusions(unit))
                Dependency(file);
        }
        finally
        {
            LibClang.clang_disposeTranslationUnit(unit);
        }
    }

    private XElement ParseRequest(HeaderRequest request)
    {
        var node = new XElement("header", new XAttribute("name", request.Header));
        if (request.Macros is not null)
            node.Add(new XAttribute("macros", string.Join(' ', request.Macros)));

        string[] candidates;
        var reachable = Reachable(resolvedHeaders[request.Header]);
        if (request.Macros is not null)
            candidates = request.Macros.ToArray();
        else
        {
            var owned = macros.Where(macro => reachable.Contains(macro.File) && ownership.Owns(macro.File)).ToArray();
            foreach (var name in owned.Where(macro => macro.FunctionLike).Select(macro => macro.Name).Distinct(StringComparer.Ordinal))
                Exclude(node, name, "macro", "function-like macro");
            candidates = owned.Where(macro => !macro.FunctionLike && macro.HasBody && !macro.SelfReference).Select(macro => macro.Name)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }

        // Each candidate macro occupies three lines after the includes, followed by one prototype line for each variadic
        // call shape of a function this request declares, whose parameters are the declared argument types. A leading
        // named parameter makes a lone identifier read as a type name rather than an old-style parameter list, and the
        // pragmas reject an unknown type name taken as an implicit int parameter or an undeclared struct tag.
        var calls = request.Macros is not null ? [] : variadics.Select((variadic, index) => (Request: variadic, Index: index))
            .Where(call => functionFiles.TryGetValue(call.Request.Function, out var files) && files.Overlaps(reachable)).ToArray();
        var source = new StringBuilder();
        foreach (var header in request.Prerequisites.Append(request.Header))
            source.Append("#include <").Append(header).Append(">\n");
        var firstMacroLine = (uint)request.Prerequisites.Count + 2;
        foreach (var macro in candidates)
            source.Append("#ifdef ").Append(macro).Append('\n').Append("static __auto_type ").Append(MacroPrefix).Append(macro)
                .Append(" = ").Append(macro).Append(";\n#endif\n");
        var firstVariadicLine = firstMacroLine + 3 * (uint)candidates.Length;
        if (calls.Length != 0)
        {
            source.Append("#pragma clang diagnostic error \"-Wimplicit-int\"\n#pragma clang diagnostic error \"-Wvisibility\"\n");
            firstVariadicLine += 2;
        }
        foreach (var call in calls)
            source.Append("static void ").Append(VariadicPrefix).Append(call.Index).Append("(int ").Append(VariadicPrefix)
                .Append(call.Request.Arguments.Count == 0 ? "" : ", " + call.Request.ArgumentKey).Append(");\n");
        var mainFile = Path.Combine(workDirectory, string.Concat(request.Key.Select(character => char.IsAsciiLetterOrDigit(character) ? character : '_')) + ".c");
        var unit = ParseUnit(mainFile, source.ToString(), LibClang.ParseSkipFunctionBodies, out var diagnostics);
        try
        {
            ThrowOnErrors(diagnostics, request.Header, diagnostic => !IsSameFile(diagnostic.File, mainFile) || diagnostic.Line < firstMacroLine);
            var macroErrors = diagnostics.Where(diagnostic => diagnostic.Severity >= 3 && IsSameFile(diagnostic.File, mainFile) &&
                    diagnostic.Line >= firstMacroLine && diagnostic.Line < firstVariadicLine)
                .GroupBy(diagnostic => (int)(diagnostic.Line - firstMacroLine) / 3)
                .ToDictionary(group => group.Key, group => group.First().Summary);
            var variadicErrors = diagnostics.Where(diagnostic => diagnostic.Severity >= 3 && IsSameFile(diagnostic.File, mainFile) && diagnostic.Line >= firstVariadicLine)
                .GroupBy(diagnostic => (int)(diagnostic.Line - firstVariadicLine))
                .ToDictionary(group => group.Key, group => group.First().Summary);
            var children = LibClang.Children(LibClang.clang_getTranslationUnitCursor(unit));
            var prototypes = children.Where(cursor => cursor.Kind == CursorKind.FunctionDecl && IsSameFile(DeclarationFile(cursor), mainFile))
                .Select(cursor => (Cursor: cursor, Name: LibClang.Spelling(cursor)))
                .Where(prototype => prototype.Name.StartsWith(VariadicPrefix, StringComparison.Ordinal))
                .ToDictionary(prototype => int.Parse(prototype.Name[VariadicPrefix.Length..], CultureInfo.InvariantCulture), prototype => prototype.Cursor);
            var declaredCalls = calls.Select((call, line) => new DeclaredCall(call.Request,
                    !variadicErrors.ContainsKey(line) && prototypes.TryGetValue(call.Index, out var prototype) ? prototype : null,
                    variadicErrors.TryGetValue(line, out var error) ? "invalid argument types: " + error : null))
                .ToLookup(call => call.Request.Function, StringComparer.Ordinal);
            var functions = new HashSet<string>(StringComparer.Ordinal);
            var constants = new HashSet<string>(StringComparer.Ordinal);
            if (request.Macros is null)
            {
                // Declarations of a prerequisite belong to its own request, not to the headers that need it.
                bool Requested(ClangCursor cursor) => Owns(cursor) && reachable.Contains(DeclarationFile(cursor));
                foreach (var cursor in children.Where(cursor => cursor.Kind == CursorKind.TypedefDecl && Requested(cursor)))
                    types.RegisterTypedef(cursor);
                foreach (var cursor in children.Where(Requested))
                {
                    switch (cursor.Kind)
                    {
                        case CursorKind.FunctionDecl when functions.Add(LibClang.Spelling(cursor)):
                            AddFunction(node, cursor, declaredCalls[LibClang.Spelling(cursor)].ToArray());
                            break;
                        case CursorKind.EnumDecl when LibClang.clang_isCursorDefinition(cursor) != 0:
                            AddEnum(node, cursor, constants);
                            break;
                        case CursorKind.StructDecl or CursorKind.UnionDecl when LibClang.clang_isCursorDefinition(cursor) != 0 &&
                            LibClang.clang_Cursor_isAnonymousRecordDecl(cursor) == 0 && IsNamed(cursor):
                            try
                            {
                                types.Record(cursor);
                            }
                            catch (NotSupportedException exception)
                            {
                                Exclude(node, LibClang.Spelling(cursor), "record", exception.Message);
                            }
                            break;
                        case CursorKind.VarDecl when LibClang.clang_getCursorLinkage(cursor) == 4:
                            Exclude(node, LibClang.Spelling(cursor), "variable", "exported data has no function import");
                            break;
                    }
                }
            }

            var evaluated = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cursor in children.Where(cursor => cursor.Kind == CursorKind.VarDecl))
            {
                var name = LibClang.Spelling(cursor);
                if (!name.StartsWith(MacroPrefix, StringComparison.Ordinal))
                    continue;
                var macro = name[MacroPrefix.Length..];
                evaluated.Add(macro);
                if (functions.Contains(macro) || !constants.Add(macro))
                    continue;
                var position = System.Array.IndexOf(candidates, macro);
                if (macroErrors.TryGetValue(position, out var error))
                    Exclude(node, macro, "macro", "not a constant expression: " + error);
                else if (EvaluateMacro(cursor) is ({ } type, { } value))
                    node.Add(new XElement("constant", new XAttribute("name", macro), new XAttribute("type", type),
                        new XAttribute("value", value), new XAttribute("origin", "macro")));
                else
                    Exclude(node, macro, "macro", "not an integer, floating-point, or string constant");
            }
            foreach (var macro in candidates.Where(macro => !evaluated.Contains(macro)))
            {
                if (request.Macros is not null)
                    Exclude(node, macro, "macro", "macro is not defined by " + request.Header);
                else if (macroErrors.TryGetValue(System.Array.IndexOf(candidates, macro), out var error))
                    Exclude(node, macro, "macro", "not a constant expression: " + error);
            }
            foreach (var file in LibClang.Inclusions(unit))
                Dependency(file);
        }
        finally
        {
            LibClang.clang_disposeTranslationUnit(unit);
        }
        return node;
    }

    private void AddFunction(XElement node, ClangCursor cursor, IReadOnlyList<DeclaredCall> calls)
    {
        var name = LibClang.Spelling(cursor);
        var type = LibClang.clang_getCursorType(cursor);
        var module = exports.Resolve(name);
        if (LibClang.clang_getCursorLinkage(cursor) != 4 || (module is null && LibClang.clang_Cursor_isFunctionInlined(cursor) != 0))
        {
            Exclude(node, name, "function", "header-only function has no exported symbol");
            return;
        }
        if (type.Kind != TypeKind.FunctionProto)
        {
            Exclude(node, name, "function", "function has no prototype");
            return;
        }
        var variadic = LibClang.clang_isFunctionTypeVariadic(type) != 0;
        if (variadic && calls.Count == 0)
        {
            Exclude(node, name, "function", "variadic function; declare the types of its variadic arguments with [Variadic]");
            return;
        }
        if (module is null)
        {
            Exclude(node, name, "function", "no selected native library exports it");
            return;
        }
        try
        {
            var convention = types.CallingConvention(type) ??
                throw new NotSupportedException($"calling convention {LibClang.clang_getFunctionTypeCallingConv(type)}");
            if (variadic && convention != "Cdecl")
                throw new NotSupportedException($"variadic function with the {convention} calling convention");
            var result = LibClang.clang_getResultType(type);
            var function = new XElement("function", new XAttribute("name", name), new XAttribute("module", module),
                new XAttribute("callingConvention", convention), new XAttribute("return", types.Lower(result, TypeUse.Return)),
                new XAttribute("stringReturn", IsConstCharPointer(result)));
            var parameterNames = new HashSet<string>(StringComparer.Ordinal);
            var fixedArguments = new List<FixedArgument>();
            var count = LibClang.clang_Cursor_getNumArguments(cursor);
            for (uint index = 0; index < count; index++)
            {
                var parameter = LibClang.clang_Cursor_getArgument(cursor, index);
                var parameterType = LibClang.clang_getCursorType(parameter);
                var parameterName = LibClang.Spelling(parameter);
                if (parameterName.Length == 0 || !parameterNames.Add(parameterName))
                    parameterNames.Add(parameterName = "argument" + index.ToString(CultureInfo.InvariantCulture));
                var lowered = types.LowerParameter(parameterType);
                fixedArguments.Add(new FixedArgument(parameterName, lowered, types.Classify(parameterType),
                    LibClang.clang_Type_getSizeOf(LibClang.clang_getCanonicalType(parameterType))));
                function.Add(new XElement("parameter", new XAttribute("name", parameterName),
                    new XAttribute("type", lowered), new XAttribute("string", IsConstCharPointer(parameterType))));
            }
            if (variadic)
            {
                function.Add(new XAttribute("variadic", true));
                foreach (var call in calls)
                    function.Add(AddCall(call, fixedArguments, parameterNames));
            }
            node.Add(function);
        }
        catch (NotSupportedException exception)
        {
            Exclude(node, name, "function", exception.Message);
        }
    }

    // The declared argument types are the parameters of a synthesized prototype. Calls whose imports take the same
    // parameter types share the import, which the id names: on WebAssembly, every call of a function shares one, as the
    // SDK's import table requires one signature per native function.
    private XElement AddCall(DeclaredCall call, IReadOnlyList<FixedArgument> fixedArguments, HashSet<string> fixedNames)
    {
        var element = new XElement("call", new XAttribute("arguments", call.Request.ArgumentKey));
        try
        {
            if (call.Error is not null || call.Prototype is not { } prototype)
                throw new NotSupportedException(call.Error ?? "the argument types were not parsed");
            if (LibClang.clang_Cursor_getNumArguments(prototype) != call.Request.Arguments.Count + 1)
                throw new NotSupportedException("each variadic argument must declare exactly one C type");
            var names = new HashSet<string>(fixedNames, StringComparer.Ordinal);
            var values = new List<VariadicArgument>();
            for (var index = 0; index < call.Request.Arguments.Count; index++)
            {
                var parameter = LibClang.clang_Cursor_getArgument(prototype, (uint)index + 1);
                var parameterType = LibClang.clang_getCursorType(parameter);
                var name = LibClang.Spelling(parameter);
                if (name.Length == 0 || !names.Add(name))
                {
                    name = "vararg" + index.ToString(CultureInfo.InvariantCulture);
                    while (!names.Add(name))
                        name += "_";
                }
                values.Add(new VariadicArgument(name, types.Variadic(parameterType)));
                element.Add(new XElement("argument", new XAttribute("name", name), new XAttribute("type", values[^1].Value.Type),
                    new XAttribute("string", IsConstCharPointer(parameterType))));
            }
            var slots = VariadicLowering.Lower(target, fixedArguments, values);
            var signature = string.Join(", ", slots.Select(slot => (string)slot.Attribute("type")!));
            element.Add(new XAttribute("id", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))[..12]), slots);
        }
        catch (NotSupportedException exception)
        {
            element.RemoveNodes();
            element.Add(new XAttribute("error", exception.Message));
        }
        return element;
    }

    private void AddEnum(XElement node, ClangCursor cursor, HashSet<string> constants)
    {
        string underlying;
        try
        {
            if (IsNamed(cursor))
                types.Enum(cursor);
            underlying = types.Integer(LibClang.clang_getCanonicalType(LibClang.clang_getEnumDeclIntegerType(cursor)));
        }
        catch (NotSupportedException exception)
        {
            Exclude(node, LibClang.Spelling(cursor), "enum", exception.Message);
            return;
        }
        var items = LibClang.Children(cursor).Where(item => item.Kind == CursorKind.EnumConstantDecl).ToArray();
        // C types the enumerators of an enum without a name or typedef as int when they fit; a named enum's
        // constants keep its underlying type, which is also the type of the generated enum.
        if (!IsNamed(cursor) && items.All(item => LibClang.clang_getEnumConstantDeclValue(item) is >= int.MinValue and <= int.MaxValue))
            underlying = "int";
        foreach (var item in items)
        {
            var name = LibClang.Spelling(item);
            if (constants.Add(name))
                node.Add(new XElement("constant", new XAttribute("name", name), new XAttribute("type", underlying),
                    new XAttribute("value", TypeModel.IntegerLiteral(underlying, TypeModel.EnumValue(item, underlying))), new XAttribute("origin", "enum")));
        }
    }

    private (string? Type, string? Value) EvaluateMacro(ClangCursor variable)
    {
        var type = LibClang.clang_getCanonicalType(LibClang.clang_getCursorType(variable));
        if (type.Kind is TypeKind.Int128 or TypeKind.UInt128 || LibClang.clang_Type_getSizeOf(type) > 8)
            return default;
        var result = LibClang.clang_Cursor_Evaluate(variable);
        if (result == 0)
            return default;
        try
        {
            switch (LibClang.clang_EvalResult_getKind(result))
            {
                case LibClang.EvalInt:
                {
                    if (type.Kind == TypeKind.Enum)
                        type = LibClang.clang_getCanonicalType(LibClang.clang_getEnumDeclIntegerType(LibClang.clang_getTypeDeclaration(type)));
                    if (type.Kind is TypeKind.Pointer or TypeKind.Record or TypeKind.Float or TypeKind.Double or TypeKind.LongDouble)
                        return default;
                    var csharp = type.Kind == TypeKind.Bool ? "byte" : types.Integer(type);
                    var bits = LibClang.clang_EvalResult_isUnsignedInt(result) != 0
                        ? LibClang.clang_EvalResult_getAsUnsigned(result)
                        : unchecked((ulong)LibClang.clang_EvalResult_getAsLongLong(result));
                    return (csharp, TypeModel.IntegerLiteral(csharp, bits));
                }
                case LibClang.EvalFloat:
                {
                    var value = LibClang.clang_EvalResult_getAsDouble(result);
                    return type.Kind switch
                    {
                        TypeKind.Float => ("float", FloatLiteral((float)value)),
                        TypeKind.Double => ("double", DoubleLiteral(value)),
                        TypeKind.LongDouble when LibClang.clang_Type_getSizeOf(type) == 8 => ("double", DoubleLiteral(value)),
                        _ => default
                    };
                }
                case LibClang.EvalStrLiteral when type.Kind == TypeKind.Pointer &&
                    LibClang.clang_getCanonicalType(LibClang.clang_getPointeeType(type)).Kind is TypeKind.CharS or TypeKind.CharU:
                {
                    var pointer = (byte*)LibClang.clang_EvalResult_getAsStr(result);
                    if (pointer == null)
                        return default;
                    try
                    {
                        var text = new UTF8Encoding(false, true).GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(pointer));
                        return ("string", SymbolDisplay.FormatLiteral(text, true));
                    }
                    catch (DecoderFallbackException)
                    {
                        return default;
                    }
                }
                default:
                    return default;
            }
        }
        catch (NotSupportedException)
        {
            return default;
        }
        finally
        {
            LibClang.clang_EvalResult_dispose(result);
        }
    }

    private static string DoubleLiteral(double value) =>
        double.IsNaN(value) ? "double.NaN" : double.IsPositiveInfinity(value) ? "double.PositiveInfinity" :
        double.IsNegativeInfinity(value) ? "double.NegativeInfinity" : value.ToString("R", CultureInfo.InvariantCulture) + "D";

    private static string FloatLiteral(float value) =>
        float.IsNaN(value) ? "float.NaN" : float.IsPositiveInfinity(value) ? "float.PositiveInfinity" :
        float.IsNegativeInfinity(value) ? "float.NegativeInfinity" : value.ToString("R", CultureInfo.InvariantCulture) + "F";

    private static long EvaluateInteger(ClangCursor variable)
    {
        var result = LibClang.clang_Cursor_Evaluate(variable);
        if (result == 0 || LibClang.clang_EvalResult_getKind(result) != LibClang.EvalInt)
            throw new InvalidOperationException($"libclang could not evaluate {LibClang.Spelling(variable)}.");
        try
        {
            return LibClang.clang_EvalResult_getAsLongLong(result);
        }
        finally
        {
            LibClang.clang_EvalResult_dispose(result);
        }
    }

    private static bool IsConstCharPointer(ClangType type)
    {
        var canonical = LibClang.clang_getCanonicalType(type);
        if (canonical.Kind != TypeKind.Pointer)
            return false;
        var pointee = LibClang.clang_getPointeeType(canonical);
        return LibClang.clang_isConstQualifiedType(pointee) != 0 &&
            LibClang.clang_getCanonicalType(pointee).Kind is TypeKind.CharS or TypeKind.CharU;
    }

    private bool IsNamed(ClangCursor cursor) =>
        SyntaxFacts.IsValidIdentifier(LibClang.Spelling(cursor)) || types.HasName(cursor);

    private bool Owns(ClangCursor cursor) => ownership.Owns(DeclarationFile(cursor));

    private static string DeclarationFile(ClangCursor cursor)
    {
        LibClang.clang_getExpansionLocation(LibClang.clang_getCursorLocation(cursor), out var file, out _, out _, out _);
        return FileKey(LibClang.FileName(file));
    }

    // libclang spells a file as it was looked up, which on Windows can mix directory separators.
    private static string FileKey(string path) => path.Length == 0 ? path : Path.GetFullPath(path);

    private HashSet<string> Reachable(string header)
    {
        var reachable = new HashSet<string>(PathComparer) { header };
        var pending = new Queue<string>([header]);
        while (pending.TryDequeue(out var file))
        {
            if (!includeGraph.TryGetValue(file, out var edges))
                continue;
            foreach (var included in edges)
                if (reachable.Add(included))
                    pending.Enqueue(included);
        }
        return reachable;
    }

    private nint ParseUnit(string mainFile, string contents, uint options, out List<Diagnostic> diagnostics)
    {
        File.WriteAllText(mainFile, contents);
        var arguments = target.CompilerArguments().Concat(LibClang.ResourceDirectory.Length != 0 ? ["-resource-dir", LibClang.ResourceDirectory] : [])
            .Concat(["-ferror-limit=0", "-Wno-everything"]).ToArray();
        var allocations = new List<nint>();
        nint unit;
        try
        {
            var file = Utf8(mainFile, allocations);
            var argv = stackalloc byte*[arguments.Length];
            for (var argument = 0; argument < arguments.Length; argument++)
                argv[argument] = Utf8(arguments[argument], allocations);
            var code = LibClang.clang_parseTranslationUnit2(index, file, argv, arguments.Length, 0, 0, options, out unit);
            if (code != 0 || unit == 0)
                throw new InvalidOperationException($"libclang failed to parse {mainFile} (error {code}). Arguments: {string.Join(' ', arguments)}");
        }
        finally
        {
            foreach (var allocation in allocations)
                Marshal.FreeCoTaskMem(allocation);
        }

        diagnostics = [];
        var log = new StringBuilder();
        for (uint position = 0; position < LibClang.clang_getNumDiagnostics(unit); position++)
        {
            var diagnostic = LibClang.clang_getDiagnostic(unit, position);
            try
            {
                LibClang.clang_getExpansionLocation(LibClang.clang_getDiagnosticLocation(diagnostic), out var file, out var line, out _, out _);
                LibClang.clang_getFileLocation(LibClang.clang_getDiagnosticLocation(diagnostic), out var spellingFile, out var spellingLine, out _, out _);
                var message = LibClang.Text(LibClang.clang_formatDiagnostic(diagnostic, 0x0b));
                var spelling = LibClang.FileName(spellingFile);
                var summary = (spelling.Length != 0 && !IsSameFile(spelling, mainFile) ? $"{Path.GetFileName(spelling)}:{spellingLine}: " : "") +
                    LibClang.Text(LibClang.clang_getDiagnosticSpelling(diagnostic));
                diagnostics.Add(new Diagnostic(LibClang.clang_getDiagnosticSeverity(diagnostic), LibClang.FileName(file), line, message, summary));
                log.AppendLine(message);
            }
            finally
            {
                LibClang.clang_disposeDiagnostic(diagnostic);
            }
        }
        File.WriteAllText(mainFile + ".diagnostics.txt", log.ToString());
        return unit;
    }

    private static byte* Utf8(string value, List<nint> allocations)
    {
        var pointer = Marshal.StringToCoTaskMemUTF8(value);
        allocations.Add(pointer);
        return (byte*)pointer;
    }

    private void ThrowOnErrors(List<Diagnostic> diagnostics, string subject, Func<Diagnostic, bool> relevant)
    {
        var errors = diagnostics.Where(diagnostic => diagnostic.Severity >= 3 && relevant(diagnostic)).Select(diagnostic => diagnostic.Message).ToArray();
        if (errors.Length != 0)
            throw new InvalidOperationException($"libclang ({LibClang.LoadedPath}) could not parse {subject} for {target.Runtime} ({target.Provider}):\n" +
                string.Join('\n', errors.Take(20)) + (errors.Length > 20 ? $"\n... and {errors.Length - 20} more errors" : "") +
                "\nInstall the matching development headers or check the configured sysroot and toolchain.");
    }

    private void Dependency(string file)
    {
        if (file.Length != 0 && File.Exists(file) && !file.StartsWith(workDirectory, StringComparison.Ordinal))
            target.DependencyFiles.Add(Path.GetFullPath(file));
    }

    private static bool IsSameFile(string left, string right) =>
        left.Length != 0 && string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void Exclude(XElement node, string name, string kind, string reason) =>
        node.Add(new XElement("excluded", new XAttribute("name", name), new XAttribute("kind", kind), new XAttribute("reason", reason)));

    private sealed record MacroDefinition(string Name, string File, bool FunctionLike, bool HasBody, bool SelfReference);

    private sealed record DeclaredCall(VariadicRequest Request, ClangCursor? Prototype, string? Error);

    private sealed record Diagnostic(int Severity, string File, uint Line, string Message, string Summary);
}
