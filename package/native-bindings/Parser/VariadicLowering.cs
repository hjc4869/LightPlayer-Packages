using System.Globalization;
using System.Xml.Linq;

namespace NativeBindings.Parser;

/// <summary>A fixed parameter of a variadic function, as lowered for its import.</summary>
internal sealed record FixedArgument(string Name, string Type, ArgumentClass Class, long Size);

/// <summary>A declared variadic argument with its parameter name.</summary>
internal sealed record VariadicArgument(string Name, VariadicType Value);

/// <summary>
/// Lowers a declared call of a variadic C function to the fixed-signature import that passes its arguments where the
/// target's variadic calling convention expects them. .NET has no portable variadic P/Invoke, so each call shape gets
/// an import of its own, and the generated wrapper converts its arguments to the import's slots.
/// </summary>
/// <remarks>
/// The manifest describes each import parameter as a <c>slot</c>: a parameter passed through (<c>value</c>, converted
/// through <c>via</c> and cast to <c>type</c>), its IEEE bits (<c>bits</c>), a dummy register filler (<c>pad</c>), or an
/// argument buffer (<c>buffer</c>, filled by <c>store</c> entries at byte offsets). The generator only renders slots.
/// </remarks>
internal static class VariadicLowering
{
    private const int ArgumentRegisters = 8;

    public static IReadOnlyList<XElement> Lower(NativeTarget target, IReadOnlyList<FixedArgument> fixedArguments, IReadOnlyList<VariadicArgument> arguments)
    {
        var slots = new List<XElement>();
        switch (Convention(target))
        {
            // Variadic arguments travel where named arguments of their types would. On x86-64 System V the caller also
            // sets %al to an upper bound of the vector registers used, which a .NET call does not: GCC and Clang
            // prologues only test it to decide whether to spill the vector registers, which integer arguments do not need.
            case Abi.Aapcs64 or Abi.SysVX64 or Abi.WindowsX64:
            {
                var abi = Convention(target);
                if (abi == Abi.SysVX64 && arguments.FirstOrDefault(argument => argument.Value.Class == ArgumentClass.Float) is { } floating)
                    throw new NotSupportedException($"Floating-point variadic argument {floating.Name} cannot be passed on x86-64 System V targets " +
                        $"({target.Runtime}): the caller must set %al, which .NET calls do not");
                slots.AddRange(fixedArguments.Select(argument => Pass(argument.Name, argument.Type)));
                // Windows x64 callees read variadic floating-point values from the home slots of the integer registers.
                slots.AddRange(arguments.Select(argument => abi == Abi.WindowsX64 && argument.Value.Class == ArgumentClass.Float
                    ? Bits(argument.Name, "double")
                    : Pass(argument.Name, argument.Value.Native, argument.Value.Via)));
                break;
            }
            // Apple ARM64 passes every variadic argument on the stack in an 8-byte slot. Dummy arguments exhaust the
            // registers a named argument of the same class would take, so the variadic ones follow on the stack.
            case Abi.AppleArm64:
            {
                RejectRecords(target, fixedArguments);
                slots.AddRange(fixedArguments.Select(argument => Pass(argument.Name, argument.Type)));
                if (arguments.Any(argument => argument.Value.Class == ArgumentClass.Integer))
                    for (var register = fixedArguments.Count(argument => argument.Class == ArgumentClass.Integer); register < ArgumentRegisters; register++)
                        slots.Add(Pad("nint"));
                if (arguments.Any(argument => argument.Value.Class == ArgumentClass.Float))
                    for (var register = fixedArguments.Count(argument => argument.Class == ArgumentClass.Float); register < ArgumentRegisters; register++)
                        slots.Add(Pad("double"));
                slots.AddRange(arguments.Select(argument => Pass(argument.Name, argument.Value.Native switch
                {
                    "int" => "long",
                    "uint" => "ulong",
                    var native => native,
                }, argument.Value.Via)));
                break;
            }
            // Windows ARM64 variadic functions use no floating-point registers, for named arguments as well: every
            // argument takes integer registers and then 8-byte stack slots.
            case Abi.WindowsArm64:
            {
                RejectRecords(target, fixedArguments);
                slots.AddRange(fixedArguments.Select(argument => argument.Class == ArgumentClass.Float
                    ? Bits(argument.Name, argument.Size == 4 ? "single" : "double")
                    : Pass(argument.Name, argument.Type)));
                slots.AddRange(arguments.Select(argument => argument.Value.Class == ArgumentClass.Float
                    ? Bits(argument.Name, "double")
                    : Pass(argument.Name, argument.Value.Native, argument.Value.Via)));
                break;
            }
            // WebAssembly passes the variadic arguments in a memory buffer, at their natural alignment, whose address is
            // an extra last parameter.
            case Abi.Wasm32:
            {
                slots.AddRange(fixedArguments.Select(argument => Pass(argument.Name, argument.Type)));
                var buffer = new XElement("slot", new XAttribute("type", "void*"));
                long offset = 0;
                foreach (var argument in arguments)
                {
                    offset = (offset + argument.Value.Alignment - 1) / argument.Value.Alignment * argument.Value.Alignment;
                    var store = Pass(argument.Name, argument.Value.Native, argument.Value.Via);
                    store.Name = "store";
                    store.Add(new XAttribute("offset", offset.ToString(CultureInfo.InvariantCulture)));
                    buffer.Add(store);
                    offset += argument.Value.Size;
                }
                buffer.Add(new XAttribute("buffer", offset.ToString(CultureInfo.InvariantCulture)));
                slots.Add(buffer);
                break;
            }
            default:
                throw new NotSupportedException($"Variadic calls are not supported on {target.Runtime}");
        }
        return slots;
    }

    private enum Abi
    {
        Unsupported,
        Aapcs64,
        AppleArm64,
        SysVX64,
        WindowsX64,
        WindowsArm64,
        Wasm32,
    }

    private static Abi Convention(NativeTarget target) => target switch
    {
        { IsBrowser: true } => Abi.Wasm32,
        { IsWindows: true, Architecture: "x64" } => Abi.WindowsX64,
        { IsWindows: true, Architecture: "arm64" } => Abi.WindowsArm64,
        { IsWindows: true } => Abi.Unsupported,
        { IsApple: true, Architecture: "arm64" } => Abi.AppleArm64,
        { Architecture: "arm64" } => Abi.Aapcs64,
        { Architecture: "x64" } => Abi.SysVX64,
        _ => Abi.Unsupported,
    };

    // Register assignment of by-value records differs between the named arguments of variadic and other functions.
    private static void RejectRecords(NativeTarget target, IReadOnlyList<FixedArgument> fixedArguments)
    {
        if (fixedArguments.FirstOrDefault(argument => argument.Class == ArgumentClass.Record) is { } record)
            throw new NotSupportedException($"By-value record parameter {record.Name} of a variadic function is not supported on {target.Runtime}");
    }

    private static XElement Pass(string name, string type, string? via = null) =>
        new("slot", new XAttribute("type", type), new XAttribute("value", name), via is null ? null : new XAttribute("via", via));

    private static XElement Bits(string name, string format) =>
        new("slot", new XAttribute("type", format == "single" ? "int" : "long"), new XAttribute("value", name), new XAttribute("bits", format));

    private static XElement Pad(string type) => new("slot", new XAttribute("type", type), new XAttribute("pad", true));
}
