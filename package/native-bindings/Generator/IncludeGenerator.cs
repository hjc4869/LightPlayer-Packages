using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LightStudio.NativeBindings.Generator;

/// <summary>Emits native imports, constants, and types for <c>[Include]</c> declarations from the build's binding manifest.</summary>
[Generator]
public sealed class IncludeGenerator : IIncrementalGenerator
{
    private const string AttributeName = "LightStudio.NativeBindings.IncludeAttribute";
    private const string VariadicAttributeName = "LightStudio.NativeBindings.VariadicAttribute";
    private const string SetLastErrorAttributeName = "LightStudio.NativeBindings.SetLastErrorAttribute";
    private const string InteropServices = "global::System.Runtime.InteropServices.";
    private const string CompilerServices = "global::System.Runtime.CompilerServices.";
    private static readonly DiagnosticDescriptor InvalidBinding = new("NB2001", "Invalid native binding",
        "{0}", "NativeBindings", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(static output => output.AddEmbeddedAttributeDefinition());
        context.RegisterPostInitializationOutput(output => output.AddSource("IncludeAttribute.g.cs", SourceText.From("""
            #nullable enable
            namespace LightStudio.NativeBindings
            {
                /// <summary>Generates members for the declarations of a C header of the selected native libraries.</summary>
                [global::Microsoft.CodeAnalysis.Embedded]
                [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
                internal sealed class IncludeAttribute : global::System.Attribute
                {
                    public IncludeAttribute(string header) { Header = header; }
                    /// <summary>Header path relative to the native include roots, using '/' separators.</summary>
                    public string Header { get; }
                    /// <summary>Generated nested class receiving the members; members are added to the annotated type when null.</summary>
                    public string? Class { get; set; }
                    /// <summary><c>BindingFlags.Public</c> or <c>BindingFlags.NonPublic</c> for the generated members.</summary>
                    public global::System.Reflection.BindingFlags Access { get; set; } = global::System.Reflection.BindingFlags.NonPublic;
                    /// <summary>Loads the header's functions from this module at run time, also in statically linked builds.</summary>
                    public string? ImportName { get; set; }
                    /// <summary>Selects only these macros, evaluated after including the header, wherever they are defined.</summary>
                    public string[]? Macros { get; set; }
                    /// <summary>Headers included before this one, for a header that only compiles after them.</summary>
                    public string[]? Prerequisites { get; set; }
                }

                /// <summary>Generates an overload of a variadic C function, declared by a header the annotated type includes, for one list of variadic argument types.</summary>
                [global::Microsoft.CodeAnalysis.Embedded]
                [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
                internal sealed class VariadicAttribute : global::System.Attribute
                {
                    public VariadicAttribute(string function, params string[] arguments) { Function = function; Arguments = arguments; }
                    /// <summary>The variadic C function.</summary>
                    public string Function { get; }
                    /// <summary>C types of the variadic arguments in call order, each optionally followed by a parameter name, such as <c>"const char *name"</c>.</summary>
                    public string[] Arguments { get; }
                    /// <summary>Name of the generated method; the function's name when null.</summary>
                    public string? Name { get; set; }
                }

                /// <summary>
                /// Declares C functions, from headers the annotated type includes, that report errors through the system's last error:
                /// <c>GetLastError</c> on Windows and <c>errno</c> elsewhere. Their generated methods save it for
                /// <see cref="global::System.Runtime.InteropServices.Marshal.GetLastPInvokeError"/>.
                /// </summary>
                [global::Microsoft.CodeAnalysis.Embedded]
                [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
                internal sealed class SetLastErrorAttribute : global::System.Attribute
                {
                    public SetLastErrorAttribute(params string[] functions) { Functions = functions; }
                    /// <summary>The C functions; a variadic function's declaration covers all its <see cref="VariadicAttribute"/> calls.</summary>
                    public string[] Functions { get; }
                }
            }
            """, Encoding.UTF8)));

        var targets = context.SyntaxProvider.ForAttributeWithMetadataName(AttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (syntax, _) => Target.Create((INamedTypeSymbol)syntax.TargetSymbol)).Collect();
        RequireInclude(context, VariadicAttributeName, "Variadic");
        RequireInclude(context, SetLastErrorAttributeName, "SetLastError");
        var manifest = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".nativebindings.xml", StringComparison.Ordinal))
            .Select(static (file, cancellation) => file.GetText(cancellation)?.ToString() ?? "")
            .Collect()
            .Select(static (texts, _) => Manifest.Parse(texts));
        var settings = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
        {
            options.GlobalOptions.TryGetValue("build_property.NativeBindingsRuntime", out var runtime);
            options.GlobalOptions.TryGetValue("build_property.NativeBindingsEmitImports", out var emitImports);
            return (Runtime: runtime ?? "", EmitImports: !string.Equals(emitImports, "false", StringComparison.OrdinalIgnoreCase));
        });
        var referencedTypes = manifest.Combine(context.CompilationProvider).Select(static (input, _) => ReferencedTypes(input.Left, input.Right));

        context.RegisterSourceOutput(targets.Combine(manifest).Combine(referencedTypes), static (output, input) =>
        {
            var ((targetList, catalog), referenced) = input;
            if (targetList.Length != 0 && catalog.Error is null)
                EmitTypes(output, catalog, referenced);
        });
        context.RegisterSourceOutput(targets.Combine(manifest).Combine(settings), static (output, input) =>
        {
            var ((targetList, catalog), (runtime, emitImports)) = input;
            if (targetList.Length != 0)
                EmitTargets(output, targetList, catalog, runtime, emitImports);
        });
    }

    // Reports function declarations on a type without includes, which generates no functions.
    private static void RequireInclude(IncrementalGeneratorInitializationContext context, string attributeName, string displayName)
    {
        var unincluded = context.SyntaxProvider.ForAttributeWithMetadataName(attributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            (syntax, _) => syntax.TargetSymbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == AttributeName)
                ? null
                : new Unincluded(displayName, syntax.TargetSymbol.ToDisplayString(), LocationInfo.From(syntax.TargetSymbol.Locations.FirstOrDefault())))
            .Where(static type => type is not null);
        context.RegisterSourceOutput(unincluded, static (output, type) =>
            Error(output, type!.Location, $"{type.Attribute} on {type.Name} requires an Include of the header that declares the function on the same type."));
    }

    private static EquatableArray<string> ReferencedTypes(Manifest manifest, Compilation compilation)
    {
        if (manifest.Root is null)
            return default;
        var names = new List<string>();
        foreach (var type in manifest.Root.Elements("types").Elements())
        {
            var name = (string)type.Attribute("name")!;
            var symbol = compilation.GetTypeByMetadataName(manifest.TypeNamespace + "." + name);
            if (symbol is not null && !SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly) &&
                compilation.IsSymbolAccessibleWithin(symbol, compilation.Assembly))
                names.Add(name);
        }
        return new EquatableArray<string>(names.ToImmutableArray());
    }

    private static void EmitTypes(SourceProductionContext output, Manifest manifest, EquatableArray<string> referenced)
    {
        var existing = new HashSet<string>(referenced, StringComparer.Ordinal);
        var source = new StringBuilder("#nullable enable\nnamespace ").Append(manifest.TypeNamespace).AppendLine(" {");
        var bitfields = false;
        foreach (var type in manifest.Root!.Elements("types").Elements())
        {
            if (existing.Contains((string)type.Attribute("name")!))
                continue;
            bitfields |= type.Elements("bitfield").Any();
            source.AppendLine(RenderType(type));
        }
        if (bitfields)
            source.AppendLine($$"""
                internal static class NativeBitfield
                {
                    public static ulong Read(ref byte storage, int bitOffset, int width, bool signed)
                    {
                        ulong value = 0;
                        for (var bit = 0; bit < width; bit++)
                        {
                            var position = bitOffset + bit;
                            if ((({{CompilerServices}}Unsafe.Add(ref storage, position >> 3) >> (position & 7)) & 1) != 0)
                                value |= 1UL << bit;
                        }
                        if (signed && width < 64 && (value & (1UL << (width - 1))) != 0)
                            value |= ulong.MaxValue << width;
                        return value;
                    }

                    public static void Write(ref byte storage, int bitOffset, int width, ulong value)
                    {
                        for (var bit = 0; bit < width; bit++)
                        {
                            var position = bitOffset + bit;
                            ref var target = ref {{CompilerServices}}Unsafe.Add(ref storage, position >> 3);
                            var mask = (byte)(1 << (position & 7));
                            target = ((value >> bit) & 1) != 0 ? (byte)(target | mask) : (byte)(target & ~mask);
                        }
                    }
                }
                """);
        source.AppendLine("}");
        output.AddSource("NativeTypes.g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
    }

    private static void EmitTargets(SourceProductionContext output, ImmutableArray<Target> targets, Manifest manifest, string runtime, bool emitImports)
    {
        if (manifest.Error is not null)
        {
            Error(output, null, manifest.Error);
            return;
        }
        var catalog = manifest.Root!;
        if ((string?)catalog.Attribute("runtime") != runtime)
        {
            Error(output, null, $"The native binding manifest targets '{(string?)catalog.Attribute("runtime")}', not NativeBindingsRuntime '{runtime}'. Rebuild the project.");
            return;
        }
        var headers = catalog.Elements("header").ToDictionary(header => HeaderKey((string)header.Attribute("name")!, (string?)header.Attribute("macros")));

        foreach (var target in targets.GroupBy(target => target.DisplayName).Select(group => group.First()))
        {
            if (target.Error is not null)
            {
                Error(output, target.Location, target.Error);
                continue;
            }
            var matched = new HashSet<VariadicDeclaration>();
            var reported = new HashSet<VariadicDeclaration>();
            foreach (var declaration in target.Variadics.Where(declaration => declaration.Error is not null))
            {
                matched.Add(declaration);
                Error(output, declaration.Location, declaration.Error!);
            }
            foreach (var declaration in target.LastErrors.Where(declaration => declaration.Error is not null))
                Error(output, declaration.Location, declaration.Error!);
            var lastErrors = new HashSet<string>(target.LastErrors.SelectMany(declaration => declaration.Functions), StringComparer.Ordinal);
            var source = new StringBuilder("#nullable enable\nusing ").Append(manifest.TypeNamespace).AppendLine(";");
            if (target.Namespace.Length != 0)
                source.Append("namespace ").Append(target.Namespace).AppendLine(" {");
            foreach (var declaration in target.Hierarchy)
                source.Append(declaration).AppendLine(" {");

            foreach (var group in target.Includes.GroupBy(include => include.Class ?? ""))
            {
                if (group.Key.Length != 0 && (!SyntaxFacts.IsValidIdentifier(group.Key) || group.Key.StartsWith("@", StringComparison.Ordinal)))
                {
                    Error(output, target.Location, $"Invalid nested class name: {group.Key}");
                    continue;
                }
                var accessValues = group.Select(include => include.Access).Distinct().ToArray();
                if (accessValues.Length != 1 || accessValues[0] is not (16 or 32))
                {
                    Error(output, target.Location, "Access must consistently be BindingFlags.Public or BindingFlags.NonPublic within each generated class.");
                    continue;
                }
                var access = accessValues[0] == 16 ? "public" : "private";
                if (group.Key.Length != 0)
                    source.Append(access).Append(" static partial class @").Append(group.Key).AppendLine(" {");

                var members = new Dictionary<string, string>(StringComparer.Ordinal);
                var overloads = new List<(VariadicDeclaration Declaration, string Key)>();
                foreach (var include in group)
                {
                    if (!headers.TryGetValue(HeaderKey(include.Header, include.Macros), out var header))
                    {
                        Error(output, target.Location, $"Header {include.Header} is absent from the native binding manifest. Rebuild the project; Include arguments must be literals.");
                        continue;
                    }
                    if (include.Macros is not null)
                    {
                        foreach (var excluded in header.Elements("excluded"))
                            Error(output, target.Location, $"Macro {(string)excluded.Attribute("name")!} from {include.Header} is unavailable: {(string)excluded.Attribute("reason")!}");
                    }
                    foreach (var member in header.Elements().Where(element => element.Name == "function" || element.Name == "constant"))
                    {
                        var name = (string)member.Attribute("name")!;
                        if ((bool?)member.Attribute("variadic") == true)
                        {
                            // A variadic function has no member of its own, only the overloads of its declared calls.
                            foreach (var variadic in target.Variadics.Where(variadic => variadic.Error is null && variadic.Function == name))
                            {
                                matched.Add(variadic);
                                var call = member.Elements("call").FirstOrDefault(call => (string?)call.Attribute("arguments") == variadic.Arguments);
                                if (call is null || call.Attribute("error") is not null)
                                {
                                    if (reported.Add(variadic))
                                        Error(output, variadic.Location, call is null
                                            ? $"The native binding manifest has no call {variadic.Display}. Rebuild the project; Variadic arguments must be literals."
                                            : $"Variadic {variadic.Display}: {(string)call.Attribute("error")!}");
                                    continue;
                                }
                                var (import, key, overload) = RenderVariadic(member, call, variadic.Name, access, include.ImportName,
                                    lastErrors.Contains(name), emitImports);
                                // Calls whose imports take the same parameters share them, as do overloads renamed with Name.
                                if (members.TryGetValue(import.Key, out var shared) && shared != import.Text)
                                {
                                    if (reported.Add(variadic))
                                        Error(output, variadic.Location, $"Conflicting native declarations for {name} in {target.DisplayName}" +
                                            $"{(group.Key.Length == 0 ? "" : "." + group.Key)}: its includes load it from different modules.");
                                    continue;
                                }
                                members[import.Key] = import.Text;
                                if (members.TryGetValue(key, out var existing) && existing != overload)
                                {
                                    if (reported.Add(variadic))
                                        Error(output, variadic.Location, $"Variadic {variadic.Display} generates {key} in " +
                                            $"{target.DisplayName}{(group.Key.Length == 0 ? "" : "." + group.Key)}, " +
                                            "like another declaration that passes its arguments differently.");
                                    continue;
                                }
                                members[key] = overload;
                                overloads.Add((variadic, key));
                            }
                            continue;
                        }
                        var declaration = member.Name == "constant"
                            ? $"{access} const {(string)member.Attribute("type")!} @{name} = {(string)member.Attribute("value")!};"
                            : RenderFunction(member, access, include.ImportName, lastErrors.Contains(name), emitImports);
                        if (members.TryGetValue(name, out var previous) && previous != declaration)
                        {
                            Error(output, target.Location, $"Conflicting native declarations for {name} in {target.DisplayName}.{group.Key}");
                            continue;
                        }
                        members[name] = declaration;
                    }
                }
                foreach (var (variadic, key) in overloads.Where(overload => members.ContainsKey(overload.Declaration.Name)))
                {
                    members.Remove(key);
                    if (reported.Add(variadic))
                        Error(output, variadic.Location, $"Variadic {variadic.Display} generates {variadic.Name}, which is also a constant or function of {target.DisplayName}. Set a different Name.");
                }
                foreach (var member in members.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    source.AppendLine(member.Value);
                if (group.Key.Length != 0)
                    source.AppendLine("}");
            }

            // The function's manifest entry in the type's includes, or the reason they have none.
            (XElement? Function, string Reason) Find(string function)
            {
                var declared = target.Includes.Where(include => include.Macros is null)
                    .Select(include => headers.TryGetValue(HeaderKey(include.Header, null), out var header) ? header : null)
                    .SelectMany(header => header?.Elements() ?? Enumerable.Empty<XElement>())
                    .Where(element => (string?)element.Attribute("name") == function).ToArray();
                var excluded = declared.FirstOrDefault(element => element.Name == "excluded" && (string?)element.Attribute("kind") == "function");
                return (declared.FirstOrDefault(element => element.Name == "function"), excluded is not null
                    ? $"{function} is unavailable: {(string)excluded.Attribute("reason")!}"
                    : $"{function} is not declared by the headers {target.DisplayName} includes.");
            }

            foreach (var variadic in target.Variadics.Where(variadic => !matched.Contains(variadic)))
            {
                var (function, reason) = Find(variadic.Function);
                Error(output, variadic.Location, $"Variadic {variadic.Display}: " +
                    (function is not null ? $"{variadic.Function} is not a variadic function." : reason));
            }
            foreach (var declaration in target.LastErrors)
            {
                foreach (var name in declaration.Functions.Distinct(StringComparer.Ordinal))
                {
                    var (function, reason) = Find(name);
                    if (function is null)
                        Error(output, declaration.Location, $"SetLastError {name}: {reason}");
                    else if ((bool?)function.Attribute("variadic") == true && !target.Variadics.Any(variadic => variadic.Function == name))
                        Error(output, declaration.Location, $"SetLastError {name}: {name} is a variadic function without [Variadic] declarations on {target.DisplayName}.");
                }
            }

            foreach (var _ in target.Hierarchy)
                source.AppendLine("}");
            if (target.Namespace.Length != 0)
                source.AppendLine("}");
            output.AddSource(HintName(target.DisplayName) + ".g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
        }
    }

    private static string RenderFunction(XElement member, string access, string? importName, bool setLastError, bool emitImports)
    {
        var name = (string)member.Attribute("name")!;
        var module = importName ?? (string)member.Attribute("module")!;
        var convention = (string?)member.Attribute("callingConvention") ?? "Cdecl";
        var parameters = member.Elements("parameter").Select(Parameter.From).ToArray();
        var returnType = (string)member.Attribute("return")!;
        var stringReturn = (bool?)member.Attribute("stringReturn") == true;
        var wrapper = setLastError || stringReturn || parameters.Any(parameter => parameter.String);
        var nativeName = wrapper ? "__native_" + name : name;
        var signature = string.Join(", ", parameters.Select(parameter => $"{parameter.Type} @{parameter.Name}"));
        var declaration = emitImports
            ? $"[{InteropServices}DllImport({SymbolDisplay.FormatLiteral(module, true)}, EntryPoint = {SymbolDisplay.FormatLiteral(name, true)}, " +
                $"ExactSpelling = true, CallingConvention = {InteropServices}CallingConvention.{(convention == "Stdcall" ? "StdCall" : "Cdecl")})]\n" +
                $"{access} static unsafe extern {returnType} @{nativeName}({signature});"
            : $"{access} static unsafe {returnType} @{nativeName}({signature}) => " +
                "throw new global::System.PlatformNotSupportedException(\"Native imports are not available in this build configuration.\");";
        if (!wrapper)
            return declaration;

        return declaration + "\n" + RenderWrapper(access, name, parameters, returnType, stringReturn, setLastError,
            $"@{nativeName}(" + string.Join(", ", parameters.Select(parameter => parameter.Argument)) + ")");
    }

    // The method that calls an import: it converts strings, and saves the system's last error when declared. The error is
    // captured right after the native call and published after the cleanup, as LibraryImport does, instead of through
    // DllImport.SetLastError, which throws in assemblies with DisableRuntimeMarshalling. The locals' prefix keeps them
    // apart from the parameter names of C library headers, such as __result.
    private static string RenderWrapper(string access, string method, Parameter[] parameters, string returnType, bool stringReturn, bool setLastError,
        string invocation, string setup = "", string stores = "")
    {
        var managedReturn = stringReturn ? "string?" : returnType;
        var strings = parameters.Where(parameter => parameter.String).ToArray();
        var body = new StringBuilder();
        body.Append(access).Append(" static unsafe ").Append(managedReturn).Append(" @").Append(method).Append('(')
            .Append(string.Join(", ", parameters.Select(parameter => $"{parameter.ManagedType} @{parameter.Name}"))).Append(")\n{\n").Append(setup);
        foreach (var parameter in strings)
            body.Append($"nint {parameter.Utf8} = 0;\n");
        if (setLastError)
            body.Append("int __nb_error;\n").Append(returnType == "void" ? "" : managedReturn + " __nb_result;\n");
        if (strings.Length != 0)
            body.Append("try\n{\n");
        foreach (var parameter in strings)
            body.Append($"{parameter.Utf8} = {InteropServices}Marshal.StringToCoTaskMemUTF8(@{parameter.Name});\n");
        body.Append(stores);
        if (setLastError)
        {
            body.Append($"{InteropServices}Marshal.SetLastSystemError(0);\n")
                .Append(stringReturn ? $"{returnType} __nb_text = " : returnType == "void" ? "" : "__nb_result = ").Append(invocation).Append(";\n")
                .Append($"__nb_error = {InteropServices}Marshal.GetLastSystemError();\n");
            if (stringReturn)
                body.Append($"__nb_result = {InteropServices}Marshal.PtrToStringUTF8((nint)__nb_text);\n");
        }
        else
            body.Append(stringReturn ? $"return {InteropServices}Marshal.PtrToStringUTF8((nint){invocation});\n" :
                returnType == "void" ? invocation + ";\n" : "return " + invocation + ";\n");
        if (strings.Length != 0)
        {
            body.Append("}\nfinally\n{\n");
            foreach (var parameter in strings)
                body.Append($"{InteropServices}Marshal.FreeCoTaskMem({parameter.Utf8});\n");
            body.Append("}\n");
        }
        if (setLastError)
            body.Append($"{InteropServices}Marshal.SetLastPInvokeError(__nb_error);\n").Append(returnType == "void" ? "" : "return __nb_result;\n");
        return body.Append('}').ToString();
    }

    // A wrapper with the declared signature converts its arguments to the slots of a private import whose parameters
    // reproduce the target's variadic calling convention, as lowered by the parser.
    private static ((string Key, string Text) Import, string Key, string Text) RenderVariadic(XElement function, XElement call, string method, string access,
        string? importName, bool setLastError, bool emitImports)
    {
        var name = (string)function.Attribute("name")!;
        var module = importName ?? (string)function.Attribute("module")!;
        var parameters = function.Elements("parameter").Concat(call.Elements("argument")).Select(Parameter.From).ToArray();
        var lookup = parameters.ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);
        var returnType = (string)function.Attribute("return")!;
        var stringReturn = (bool?)function.Attribute("stringReturn") == true;
        var import = $"__variadic_{name}_{(string)call.Attribute("id")!}";
        var slots = call.Elements("slot").ToArray();
        var importSignature = string.Join(", ", slots.Select((slot, index) => $"{(string)slot.Attribute("type")!} __slot{index}"));
        var declaration = emitImports
            ? $"[{InteropServices}DllImport({SymbolDisplay.FormatLiteral(module, true)}, EntryPoint = {SymbolDisplay.FormatLiteral(name, true)}, " +
                $"ExactSpelling = true, CallingConvention = {InteropServices}CallingConvention.Cdecl)]\n" +
                $"private static unsafe extern {returnType} @{import}({importSignature});"
            : $"private static unsafe {returnType} @{import}({importSignature}) => " +
                "throw new global::System.PlatformNotSupportedException(\"Native imports are not available in this build configuration.\");";

        string Value(XElement slot)
        {
            var type = (string)slot.Attribute("type")!;
            if ((bool?)slot.Attribute("pad") == true)
                return "default";
            var parameter = lookup[(string)slot.Attribute("value")!];
            var value = parameter.Argument;
            var actual = parameter.String ? "byte*" : parameter.Type;
            var via = (string?)slot.Attribute("via");
            if (via is not null)
                value = $"({via})({value})";
            return (string?)slot.Attribute("bits") switch
            {
                "double" => $"global::System.BitConverter.DoubleToInt64Bits((double)({value}))",
                "single" => $"global::System.BitConverter.SingleToInt32Bits((float)({value}))",
                _ when via is null && actual == type => value,
                _ => $"unchecked(({type})({value}))",
            };
        }

        var buffer = slots.FirstOrDefault(slot => slot.Attribute("buffer") is not null);
        var setup = buffer is null ? "" : $"byte* __buffer = stackalloc byte[{(long)buffer.Attribute("buffer")! + 8}];\n" +
            "__buffer = (byte*)(((nuint)__buffer + 7) & ~(nuint)7);\n";
        var stores = string.Concat((buffer?.Elements("store") ?? Enumerable.Empty<XElement>()).Select(store =>
            $"*({(string)store.Attribute("type")!}*)(__buffer + {(string)store.Attribute("offset")!}) = {Value(store)};\n"));
        var invocation = $"@{import}(" + string.Join(", ", slots.Select(slot => slot == buffer ? "__buffer" : Value(slot))) + ")";
        return ((import, declaration), method + "(" + string.Join(", ", parameters.Select(parameter => parameter.ManagedType)) + ")",
            RenderWrapper(access, method, parameters, returnType, stringReturn, setLastError, invocation, setup, stores));
    }

    private static string RenderType(XElement type)
    {
        var name = (string)type.Attribute("name")!;
        if (type.Name == "enum")
            return $"public enum @{name} : {(string)type.Attribute("type")!} {{\n" +
                string.Join(",\n", type.Elements("item").Select(item => $"@{(string)item.Attribute("name")!} = {(string)item.Attribute("value")!}")) + "\n}";
        if (type.Name == "array")
        {
            var element = (string)type.Attribute("type")!;
            var length = (long)type.Attribute("length")!;
            return $"[{InteropServices}StructLayout({InteropServices}LayoutKind.Sequential)]\n" +
                $"public unsafe struct @{name} {{\n" +
                string.Join("\n", Enumerable.Range(0, (int)length).Select(index => $"public {element} element{index};")) +
                $"\npublic {element} this[long index] {{ get {{ if ((ulong)index >= {length}UL) throw new global::System.IndexOutOfRangeException(); fixed ({element}* data = &element0) return data[index]; }} " +
                $"set {{ if ((ulong)index >= {length}UL) throw new global::System.IndexOutOfRangeException(); fixed ({element}* data = &element0) data[index] = value; }} }}\n" +
                "}";
        }
        if ((bool?)type.Attribute("incomplete") == true)
            return $"public struct @{name} {{ }}";

        var sequential = (string?)type.Attribute("layout") == "sequential";
        var source = new StringBuilder($"[{InteropServices}StructLayout({InteropServices}LayoutKind.{(sequential ? "Sequential" : "Explicit")}, " +
            $"Size = {(string)type.Attribute("size")!}, Pack = {(string)type.Attribute("alignment")!})]\n" +
            $"public unsafe struct @{name} {{\n");
        foreach (var member in type.Elements())
        {
            var memberName = (string)member.Attribute("name")!;
            var memberType = (string)member.Attribute("type")!;
            if (member.Name == "field")
                source.Append(sequential ? "" : $"[{InteropServices}FieldOffset({(string)member.Attribute("offset")!})] ")
                    .Append("public ").Append(memberType).Append(" @").Append(memberName).Append(";\n");
            else if (member.Name == "bitfield")
            {
                var storage = $"ref {CompilerServices}Unsafe.As<{name}, byte>(ref this), {(string)member.Attribute("bitOffset")!}, {(string)member.Attribute("width")!}";
                source.Append($"public {memberType} @{memberName} {{ get => unchecked(({memberType})NativeBitfield.Read(" +
                    $"{storage}, {((bool?)member.Attribute("signed") == true ? "true" : "false")})); " +
                    $"set => NativeBitfield.Write({storage}, unchecked((ulong)value)); }}\n");
            }
            else if (member.Name == "flexible")
                source.Append($"public {memberType}* @{memberName} => ({memberType}*)((byte*){CompilerServices}Unsafe.AsPointer(ref this) + {(string)member.Attribute("offset")!});\n");
        }
        return source.Append('}').ToString();
    }

    private static string HeaderKey(string header, string? macros) => macros is null ? header : header + "?" + macros;

    private static string HintName(string displayName) =>
        string.Concat(displayName.Select(character => char.IsLetterOrDigit(character) || character == '.' ? character : '_'));

    private static void Error(SourceProductionContext output, LocationInfo? location, string message) =>
        output.ReportDiagnostic(Diagnostic.Create(InvalidBinding, location?.ToLocation(), message));

    private sealed class Manifest
    {
        public XElement? Root { get; private set; }
        public string TypeNamespace { get; private set; } = "";
        public string? Error { get; private set; }

        public static Manifest Parse(ImmutableArray<string> texts)
        {
            if (texts.Length != 1 || texts[0].Length == 0)
                return new Manifest { Error = "Build the project to create exactly one native binding manifest (*.nativebindings.xml)." };
            try
            {
                var root = XDocument.Parse(texts[0]).Root!;
                if ((string?)root.Attribute("schema") != "3")
                    return new Manifest { Error = "The native binding manifest uses an unsupported schema. Rebuild the project." };
                return new Manifest { Root = root, TypeNamespace = (string?)root.Attribute("typeNamespace") ?? "LightStudio.NativeBindings.Types" };
            }
            catch (XmlException exception)
            {
                return new Manifest { Error = $"Invalid native binding manifest: {exception.Message}" };
            }
        }
    }

    private sealed record Include(string Header, string? Class, int Access, string? ImportName, string? Macros);

    /// <summary>A parameter of a generated method. A string is passed to the import as the UTF-8 copy the method makes.</summary>
    private sealed record Parameter(string Name, string Type, bool String)
    {
        public string ManagedType => String ? "string?" : Type;

        public string Utf8 => "__utf8_" + Name;

        public string Argument => String ? $"(byte*){Utf8}" : "@" + Name;

        public static Parameter From(XElement element) => new((string)element.Attribute("name")!, (string)element.Attribute("type")!,
            (bool?)element.Attribute("string") == true);
    }

    /// <summary>A <c>[Variadic]</c> declaration: <see cref="Arguments"/> identifies the call in the manifest.</summary>
    private sealed record VariadicDeclaration(string Function, string Arguments, string Name, LocationInfo? Location, string? Error)
    {
        public string Display => Function + "(" + Arguments + ")";
    }

    /// <summary>A <c>[SetLastError]</c> declaration of the functions whose methods save the system's last error.</summary>
    private sealed record LastErrorDeclaration(EquatableArray<string> Functions, LocationInfo? Location, string? Error);

    private sealed record Unincluded(string Attribute, string Name, LocationInfo? Location);

    private sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(Location? location) => location is null || location.SourceTree is null
            ? null
            : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }

    private sealed record Target(string DisplayName, string Namespace, EquatableArray<string> Hierarchy, EquatableArray<Include> Includes,
        EquatableArray<VariadicDeclaration> Variadics, EquatableArray<LastErrorDeclaration> LastErrors, LocationInfo? Location, string? Error)
    {
        public static Target Create(INamedTypeSymbol symbol)
        {
            var hierarchy = new Stack<INamedTypeSymbol>();
            for (var current = symbol; current is not null; current = current.ContainingType)
                hierarchy.Push(current);
            string? error = null;
            if (hierarchy.Any(type => type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.TypeParameters.Length != 0 ||
                type.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is not TypeDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword))))
                error = "Include requires non-generic partial classes or structs, including all containing types.";
            var includes = symbol.GetAttributes().Where(attribute => attribute.AttributeClass?.ToDisplayString() == AttributeName).Select(attribute =>
            {
                string? Named(string name) => attribute.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value.Value as string;
                var access = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "Access").Value.Value is int value ? value : 32;
                var macros = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "Macros").Value is { Kind: TypedConstantKind.Array } array
                    ? string.Join(" ", array.Values.Select(item => item.Value as string).Where(item => item is not null).Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal))
                    : null;
                return new Include(attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "", Named("Class"), access, Named("ImportName"), macros);
            }).ToImmutableArray();
            var location = LocationInfo.From(symbol.Locations.FirstOrDefault());
            var variadics = symbol.GetAttributes().Where(attribute => attribute.AttributeClass?.ToDisplayString() == VariadicAttributeName).Select(attribute =>
            {
                var function = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
                var arguments = attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1] is { Kind: TypedConstantKind.Array, IsNull: false } array
                    ? array.Values.Select(item => item.Value as string).ToArray()
                    : new string?[0];
                var name = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "Name").Value.Value as string;
                var error = string.IsNullOrEmpty(function) || arguments.Any(argument => argument is null)
                    ? "Variadic requires a function name and literal argument types."
                    : name is not null && (!SyntaxFacts.IsValidIdentifier(name) || name.StartsWith("@", StringComparison.Ordinal))
                        ? $"Invalid Variadic method name: {name}"
                        : null;
                return new VariadicDeclaration(function ?? "", string.Join(", ", arguments), name ?? function ?? "",
                    LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()) ?? location, error);
            }).ToImmutableArray();
            var lastErrors = symbol.GetAttributes().Where(attribute => attribute.AttributeClass?.ToDisplayString() == SetLastErrorAttributeName).Select(attribute =>
            {
                var functions = attribute.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Array, IsNull: false } array
                    ? array.Values.Select(item => item.Value as string).ToArray()
                    : new string?[0];
                return new LastErrorDeclaration(new EquatableArray<string>(functions.Where(function => !string.IsNullOrEmpty(function)).Select(function => function!).ToImmutableArray()),
                    LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()) ?? location,
                    functions.Length == 0 || functions.Any(string.IsNullOrEmpty) ? "SetLastError requires the names of C functions." : null);
            }).ToImmutableArray();
            var declarations = hierarchy.Select(type => AccessModifier(type.DeclaredAccessibility) + (type.IsStatic ? " static" : "") +
                (type.IsReadOnly ? " readonly" : "") + " partial " + (type.IsRecord ? "record " : "") +
                (type.TypeKind == TypeKind.Struct ? "struct @" : "class @") + type.Name).ToImmutableArray();
            return new Target(symbol.ToDisplayString(), symbol.ContainingNamespace.IsGlobalNamespace ? "" : symbol.ContainingNamespace.ToDisplayString(),
                new EquatableArray<string>(declarations), new EquatableArray<Include>(includes), new EquatableArray<VariadicDeclaration>(variadics),
                new EquatableArray<LastErrorDeclaration>(lastErrors), location, error);
        }

        private static string AccessModifier(Accessibility accessibility) => accessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => "public",
            Microsoft.CodeAnalysis.Accessibility.Private => "private",
            Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
            Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
            Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
            _ => "internal"
        };
    }

    private readonly struct EquatableArray<T>(ImmutableArray<T> items) : IEquatable<EquatableArray<T>>, IEnumerable<T>
    {
        private readonly ImmutableArray<T> items = items;

        public bool Equals(EquatableArray<T> other) => items.IsDefaultOrEmpty ? other.items.IsDefaultOrEmpty : !other.items.IsDefault && items.SequenceEqual(other.items);

        public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

        public override int GetHashCode() => items.IsDefaultOrEmpty ? 0 : items.Aggregate(17, (hash, item) => hash * 31 + (item?.GetHashCode() ?? 0));

        public IEnumerator<T> GetEnumerator() => (items.IsDefault ? ImmutableArray<T>.Empty : items).AsEnumerable().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
