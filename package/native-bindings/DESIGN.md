# NativeBindings design

## Status and scope

LightStudio.NativeBindings generates C# declarations from `[Include]` attributes; the [README](README.md) documents its usage, providers, linkage modes, properties, and build prerequisites. Supported targets are Linux x64/ARM64 with system, SDK, or packaged libraries, Windows x64/ARM64, macOS ARM64, iOS device/simulator ARM64, Android x64/ARM64 with packaged or NDK platform libraries, and Emscripten wasm32. Native parsing uses the libclang C API in a build-host process; Roslyn consumes its normalized manifest.

This document describes the complete design contract. [Remaining work](#remaining-work) lists the parts that are not implemented.

The binding surface is exported C functions, C value macros, enum values, and the native types required to use them. C++ declarations, object models, name mangling, and automatic ownership wrappers are outside the surface. A library can internally use C++ and require C++ runtime link dependencies while exposing a supported C API.

## Current implementation

The parser derives compiler search paths rather than appending installation-specific include directories. Header provenance resolves symlinks, including aliased SDK roots and include subdirectories. A cross-target request without a matching package profile/toolchain fails instead of using host declarations. MSBuild passes the parser's options, source list, and C# conditional symbols through files, keeping diagnostics independent of command-line length and respecting active platform branches.

The extractor supports literal include arguments, exported C functions, integer, floating-point, and string macros, typed enums, native records/unions with bitfields and flexible array members, fixed arrays, and callbacks. Records retain native size, alignment, and offsets. Scalar-only records use sequential layout only after validating every offset and the final size; other records use explicit layout. Callback parameters lower to `void*` for wasm interpreter compatibility, while callback fields retain typed function pointers. Callers supply an explicitly typed function pointer when taking a managed method's address.

Variadic exports are callable for the argument lists a project declares; each declared call is lowered to a fixed-signature import for the target's variadic calling convention. Inline-only functions, variadic exports without declarations, unsupported primitives, by-value records without sequential layout, and unresolved exports are named exclusions in the manifest. Complex by-value aggregates still require backend-specific conformance checks. Declarations, layouts, and macro values come from the same libclang translation units. PE forwarders require additional provider resolution and fail explicitly. Successful generation is not full SDK acceptance.

## Core decisions

| Concern | Decision |
| --- | --- |
| Frontend | Use the libclang C API with explicit C language settings and target arguments, preferring the target toolchain's libclang. Own type lowering and C# emission. |
| Build architecture | Run native parsing and binary inspection outside Roslyn; provide a normalized binding model as `AdditionalFiles`. |
| ABI | Generate for one exact ABI profile and native build. Never infer target widths from the machine running the generator. |
| Provider selection | Resolve header-declared symbols against the selected native assets, not a hard-coded header-to-library dictionary. |
| Runtime code | Emit static unmanaged declarations and native layouts suitable for trimming and AOT. |
| Static linking | Coordinate import tokens, direct P/Invoke selection, archives, and native linker dependencies through MSBuild. |
| Ambiguity | Reject missing target information, incompatible assets, conflicting declarations, and ambiguous providers. |
| Coverage | Account for every selected declaration and macro with an emitted member or an explicit diagnostic/report disposition. |
| Neutrality | Library-specific choices, such as which provider, profile, or linkage a library uses on a runtime, belong to the consuming repository's configuration or the native package's manifest and targets, never to the toolkit. |

Changing a macro's integer type or replacing `ulong` with `nuint` alone is insufficient: records also depend on alignment, packing, unions, compiler conventions, feature macros, and versioned headers. An export table proves symbol availability, not a function signature or record layout.

## Developer surface

```csharp
using System.Reflection;
using LightStudio.NativeBindings;

[Include("example/codec.h", Class = "codec", Access = BindingFlags.Public)]
[Include("example/format.h", Class = "format", Access = BindingFlags.Public)]
[Include("example/util.h", Access = BindingFlags.Public)]
public static partial class Native;
```

The argument is a logical include path resolved against the selected provider's include roots and configured sysroot. It does not identify an operating-system library. `Class` selects a generated nested partial class; omitting it adds members to the annotated class. The annotated type and its containing types must be non-generic partial classes or structs; other declaration forms receive a diagnostic.

`Access` accepts exactly `BindingFlags.Public` or `BindingFlags.NonPublic`. Public generates public members and public generated nested classes; NonPublic generates private ones. It is not a general interpretation of reflection's search flags. The default is NonPublic. A containing type still limits effective accessibility, and settings for one generated member container must agree.

`ImportName` optionally overrides the P/Invoke module name of the imports of one header:

```csharp
[Include("example/codec.h", ImportName = "custom-codec")]
internal static partial class CustomCodec;
```

Static builds use the project-wide `NativeBindingsImportName` token for every other header, so an override keeps the named functions loaded at run time where the process must call the implementation it already runs on, such as the GLES driver whose context the application owns while the image also carries another implementation of the same entry points, or EGL, whose extension entry points a device exports only when it has them. An import token is distinct from the library that owns the symbol and from the archive that satisfies a native link. In static mode, one token can cover symbols supplied by several archives. An override must resolve all affected symbols through a verified module or an explicit application resolver contract. It cannot silently redirect functions from multiple libraries to one unrelated DLL.

`Prerequisites` names headers included before the requested one in its translation unit, for extension headers that only compile after their core header; the prerequisites' own declarations are generated only by their own includes.

`[Variadic]` declares the variadic argument types of one call of a variadic function that the type's includes declare:

```csharp
[Include("example/log.h", Access = BindingFlags.Public)]
[Variadic("example_log", "const char *text")]
[Variadic("example_log", "int64_t value", Name = "example_log_value")]
public static partial class Log;
```

Argument types are C parameter declarations, optionally named, parsed by the target compiler in the header's translation unit as the parameters of a synthesized prototype, so their widths, typedefs, and records are those of the selected ABI rather than of a C# spelling. The generated method's parameters keep the declared types, the call applies C's default argument promotions to them, and the method overloads the function's other declared calls unless `Name` is set. A declaration that matches no variadic function of the type's includes, uses an unsupported type, or cannot be lowered for the target is a diagnostic at the attribute.

`[SetLastError]` names the functions whose contract reports errors through the system's last error:

```csharp
[Include("example/device.h", Access = BindingFlags.Public)]
[SetLastError("example_open", "example_close")]
public static partial class Device;
```

The declaration is explicit because no input implies it: C headers, their compiler attributes, and export tables do not distinguish these functions, and saving the error of every call would present unrelated values as results and add their cost to every import. It belongs to the type rather than to one include, since a function often reaches a class through several headers. It changes only the generated method, so the generator reads it and the manifest does not record it. A name without a generated function is a diagnostic at the attribute.

Repeated includes are merged by declaration identity within each destination. Conflicting native definitions, access settings, library decisions, or user-declared members are diagnostics. C# keywords are escaped without changing the native entry point. Generated hint names derive from the annotated type names, not source order or absolute paths.

### Selection semantics

Each root header is parsed in its own translation unit using the same selected build profile. Declarations in transitively included headers from the selected native package are included; system-header types are followed as dependencies without exposing the entire C library. An include root that is also one of the toolchain's default include directories contains unrelated libraries, so ownership there is limited to the first path component of each requested include path, extended to the headers that owned headers include with quoted includes; a project includes a header from every such directory it needs. `Macros` narrows a request to named macros, which can come from any header.

Externally visible functions with matching providers are emitted. Internal-linkage and inline-only functions are classified separately. Exported symbols with no header declaration cannot be safely typed and are reported, not guessed. Exported data symbols require an explicit data-binding facility or a diagnostic, never a function import.

Value macros include object-like expressions with a compile-time value. Include guards, annotations, token fragments, and function-like macros receive distinct classifications. Declared variadic calls are imported directly. An opt-in fixed-signature C wrapper can expose a selected function-like macro or a variadic call the managed lowering cannot express; arbitrary preprocessor programs are not translated into managed code.

## Package structure

The package has three cooperating parts:

1. MSBuild integration for target selection, output separation, reference propagation, request options, diagnostics, and link inputs. The `IncludeAttribute` contract is generated into each enabled project, so consumers need no runtime assembly.
2. A host tool that collects requests, loads libclang, reads native binaries, evaluates constants, and writes the normalized model.
3. A small `netstandard2.0` Roslyn incremental generator that reads declared inputs and emits C#.

libclang is loaded for the **build host**, independently of the consumer RID. A Linux build host may parse a Windows or wasm profile using that profile's sysroot. Unsupported hosts or a missing libclang fail with an actionable diagnostic. Tool launch does not silently choose the host's installed headers or compiler defaults.

The host tool is prebuilt, AnyCPU, and framework-dependent, and runs through the build's `dotnet` host, so consumer global properties such as `RuntimeIdentifier`, `SelfContained`, or `PublishAot` never apply to it. Roslyn never loads libclang, launches processes, or searches the package cache.

Raw imports are emitted as blittable `DllImport` members. A generator cannot rely on another source generator processing its newly generated `LibraryImport` declarations in the same compilation. If production later uses `LibraryImport`, its input must be materialized before Roslyn compilation or the interop implementation must be emitted directly.

### Planned controls

The [documented properties](README.md#properties) are implemented. The following controls are planned:

| Property/item | Contract |
| --- | --- |
| `NativeBindingsManageDirectPInvoke` | Disables the automatic direct-import entries of NativeAOT executables; application-supplied entries must then be compatible. |
| `NativeBindingLibrary` | Additional native candidates with target, role, identity, and link metadata. |
| `NativeBindingSymbolOverride` | Disambiguates a particular symbol's provider or import token, with a reason recorded in the report. |
| `NativeBindingExclude` | Explicitly excludes a named unsupported declaration, with a reason. |
| `NativeBindingsStrict` | Treats unsupported callable signatures and unresolved required imports as errors; enabled for production builds. |

SDK defaults, per-library metadata, project overrides, and attribute overrides have explicit precedence: attribute, project symbol override, project default, then package profile. Contradictions with the selected ABI or available symbols are errors regardless of precedence.

## Target profile

A profile describes more than a RID. Its canonical identity includes:

- Target triple, operating system, architecture, endianness, pointer model, and calling convention.
- Native compiler family/version and ABI mode, including MSVC versus MinGW, libc/CRT selection, packing, signedness of plain `char`, and enum options.
- Sysroot and SDK identity, deployment/API minimums, include search order, and predefined/explicit feature macros.
- Native package/build identity, header-tree hash, library hashes, versions, and relevant configure flags.
- For WebAssembly, Emscripten toolchain version, memory model, threading, SIMD, exception mode, and link flavor.
- libclang version, extraction-tool version, model schema, generator version, and lowering-policy version.

Clang's target information determines builtin size/alignment. The parser records typedef chains as well as their canonical types, so `size_t`, `ptrdiff_t`, `intptr_t`, and `uintptr_t` are auditable even when emitted as fixed-width primitives. Pointer-containing records remain target-specific.

| Example profile | Pointer | C `long` | `size_t` | Additional constraints |
| --- | --- | --- | --- | --- |
| Linux x64, GNU LP64 | 64 | 64 | 64 | SysV AMD64 calls, glibc or musl profile selected explicitly. |
| Windows x64, MSVC LLP64 | 64 | 32 | 64 | MSVC layout, Windows SDK/UCRT, Windows x64 aggregate ABI. |
| Windows ARM64, MSVC | 64 | 32 | 64 | Windows ARM64 calling and aggregate rules. |
| Emscripten wasm32 | 32 | 32 | 32 | Exact SDK sysroot and threading/SIMD flavor; 64-bit integers remain 64-bit. |
| Android ARM64 | 64 | 64 | 64 | NDK/API level, Bionic, platform native dependencies. |
| Apple ARM64 | 64 | 64 | 64 | Device/simulator distinction, deployment target, platform frameworks. |

These are explanatory examples, not a replacement for compiler-derived metadata. A missing profile is an error. An AnyCPU reference assembly is not a portable binding implementation. Every inner build gets a single profile; output and intermediate paths include its selection so parallel platform builds cannot overwrite one another.

## Native NuGet contract

Native packages add headers and profile manifests alongside their existing runtime/static assets. Existing package asset paths and consumers remain compatible; header support is additive.

An illustrative package layout is:

```text
build/Example.Native.props
build/Example.Native.targets
native-bindings/manifest.json
native-bindings/profiles/win-x64-shared/include/example/codec.h
native-bindings/profiles/win-x64-shared/include/example/config.h
native-bindings/profiles/wasm-mt-em3/include/example/codec.h
native-bindings/profiles/wasm-mt-em3/include/example/config.h
runtimes/win-x64/native/example-codec-4.dll
static/win-x64/example-codec.lib
static/wasm-mt-em3/libexample-codec.a
```

Profile directory names are manifest keys, not parsing conventions. Headers are the installed public headers from the exact native build, including generated configuration/version headers and recursively required public dependencies. Common header files may be content-deduplicated internally, but each profile has a complete logical include tree. Headers from a source tag alone are insufficient when build-generated headers differ.

Profile selection uses only the manifest's structured fields: runtime identifier, library roles, and for WebAssembly the threading model and Emscripten version. A package that publishes several profiles for one runtime and role either distinguishes them through these fields or leaves the choice to `NativeBindingsProfile`.

### Manifest fields

| Area | Required information |
| --- | --- |
| Identity | Schema version, package ID/version, native build ID, content hashes, upstream revision, provenance. |
| Profiles | Explicit target/ABI fields, toolchain/sysroot references, defines, undefines, ordered include roots. |
| Headers | Logical root, physical package-relative path, recursive dependency identity, profile membership. |
| Libraries | Stable logical ID, asset role, package-relative file, architecture, build/profile identity, hash. |
| Shared assets | SONAME, DLL identity, or Mach-O install name; symbol versions, export/forwarding metadata. |
| Static assets | Archive format, import-library versus implementation-archive role, member/symbol index, bitcode/toolchain requirements. |
| Link requirements | Ordered archives, cyclic groups, system libraries, frameworks, search paths, required flags, retention rules. |
| Features | Availability of optional symbols, major/version constants, thread/SIMD flavor, compatibility requirements. |
| Distribution | License notices and redistribution requirements for headers, parser/runtime assets, and native dependencies. |

All paths are package-relative, normalized, and constrained to the package root. Symlinks and extraction paths are checked for traversal. A manifest cannot inject arbitrary shell commands. Link options are structured data with a validated platform-specific vocabulary.

The package can ship a symbol index and normalized header model to accelerate consumers. Their hashes bind them to the actual binaries, headers, frontend, and ABI profile. Missing or incompatible cached metadata triggers a supported extraction path or a clear failure, not a guessed model.

### Asset resolution

After restore, the selected package directory and profile identify the assets for the **consumer** TFM/RID. The toolkit does not scan every installed package version or every RID folder. Static archives often live outside NuGet's normal `runtimeTargets` layout; package-provided items/manifests supply them explicitly.

The selected shared/static library set, headers, native dependency closure, and profile must agree on build identity. RID fallback cannot silently select a different ABI, CRT, threading model, or architecture. Multiple builds of one library in the graph require an explicit choice or isolated binding assemblies.

System libraries, including distribution or Flatpak SDK builds, are a separate explicit provider. Their SDK/sysroot, headers, development links, package versions, and runtime library contract must be supplied and fingerprinted. Package discovery does not fall back to `/usr/include` when packaged headers are absent.

## Build pipeline

1. **Collect requests.** A managed precompile task uses Roslyn with the consumer's actual source files, parse options, preprocessor symbols, references, and attribute contract. It resolves aliases and compile-time constants semantically. Missing generated members need not prevent request extraction. Include attributes produced by another source generator require a precompile input path; generator execution ordering cannot resolve that cycle.
2. **Resolve assets.** Select the target profile, headers, libraries, sysroot, and native link graph from restored package metadata and explicit overrides.
3. **Validate identity.** Check hashes, architecture, object formats, ABI/feature options, and the agreement between the request, native build, and target SDK.
4. **Parse C.** Invoke a cancellable host process with fixed language settings, target triple, include paths, definitions, and diagnostics. libclang provides declarations, types, and layouts.
5. **Evaluate constants.** Use the same libclang translation units and target options for macro expansion, type determination, and constant evaluation.
6. **Index providers.** Read native shared/export tables or archive symbols without loading the target library into the host process.
7. **Lower and validate.** Resolve declarations, type dependencies, provider ownership, record/call ABI support, collisions, and unsupported constructs.
8. **Materialize build inputs.** Atomically write the normalized model, coverage report, dependency file, and link plan under a profile-specific intermediate directory.
9. **Emit C#.** The Roslyn generator consumes only the model, semantic include requests, and compiler-visible configuration. It reports source-located diagnostics and deterministic generated code.
10. **Compile and link.** Validate the final import/link plan against the actual native SDK inputs before publishing.

Roslyn cannot add `NativeLibrary`, `NativeFileReference`, or linker options. Those effects belong to the precompile MSBuild pipeline. No runtime reflection, `Reflection.Emit`, or dynamic IL is needed for normal generated calls.

The host tool is a trust boundary for native parsers processing package-provided headers and binaries. It has bounded concurrency, cancellation/timeout termination, retained stderr, and no runtime execution of target binaries. Tool versions are pinned, extraction is offline after restore, and diagnostics preserve crash/error details.

## Symbol ownership and import names

The resolver creates an index from `(target profile, link mode, symbol, symbol version)` to provider candidates. It resolves functions individually; one header closure can legitimately import from several libraries of the same package.

Resolution follows these steps:

1. Restrict candidates to selected assets and their declared dependency closure, with matching architecture and ABI.
2. Keep usable definitions: public exported functions for dynamic imports, or linkable definitions in implementation archives for static imports. Reject undefined references, local symbols, and hidden dynamic symbols.
3. Normalize platform export syntax while retaining original entry-point names, version information, and provenance. Collapse aliases of the same binary identity.
4. Apply a verified package ownership rule or explicit symbol override when present.
5. Accept exactly one compatible provider. Report all candidates for ambiguity, and the searched assets for a missing required symbol.
6. Choose an import token from that provider's runtime identity or the configured direct-link contract. Independently retain its actual link asset.

Do not choose the first directory entry or infer ownership from a function prefix. Native linkers have weak/strong and search-order rules, but the generated contract must make the resulting choice reproducible. An explicit profile can encode such rules; accidental search-order selection is not a default policy.

### Object formats

| Format | Required handling |
| --- | --- |
| ELF shared | `.dynsym`, binding/visibility, architecture/class/endianness, `DT_SONAME`, default and non-default symbol versions, IFUNC where supported. |
| PE/COFF DLL | Export directory, named/ordinal exports, forwarders, architecture, exact decoration/calling convention. |
| COFF libraries | Distinguish DLL import libraries from implementation archives; preserve import descriptors and reject an import library as proof of static implementation. |
| Mach-O | Architecture slice, exported symbols/export trie, install name, re-exports, platform/deployment constraints. |
| Static archives | Member indexes, weak/strong definitions, duplicate providers, thin-archive path validation, and unresolved dependency edges. |
| Wasm/LLVM archives | Toolchain-matched symbol extraction, bitcode object support, wasm feature constraints, module/import-table metadata. |

ELF and PE/COFF DLL exports are read with structured readers. Archives are indexed through the target toolchain's `nm` or `llvm-nm`, and Mach-O libraries through Xcode's `nm` and `otool`. Never `dlopen` foreign binaries to discover exports.

ELF non-default symbol versions need an explicit supported versioned-resolution mechanism; an ordinary `DllImport` name cannot encode arbitrary `dlvsym` behavior. PE forwarders and Mach-O re-exports must resolve to compatible selected dependencies or a declared OS contract. Ordinal-only functions need explicit metadata. Unknown cases fail closed.

## Type and layout generation

### Scalars and enums

Builtin integer widths, signedness, alignment, and typedef origins come from the target frontend. The default raw representation uses fixed-width C# primitives for ABI-sensitive integer typedefs and unsafe pointers for addresses. On wasm32, `size_t` lowers to 32 bits; on MSVC x64, C `long` remains 32 bits. `nint`/`nuint` conveniences can be emitted only when the selected runtime's pointer-sized representation is verified; they do not make the assembly portable.

C `_Bool` is represented by its verified native storage in the raw layer rather than default C# bool marshaling. C `char` is not C# `char`; signedness and byte-oriented string conventions are explicit. `wchar_t`, `long double`, 128-bit integers, vector types, and platform-specific arithmetic types require verified lowering or a diagnostic.

Preserve enum underlying types and values. Expose enumerators as class constants as requested; named enum types can also support typed signatures. Aliases, unsigned high-bit values, and negative values are emitted from evaluated bits with explicit casts, not reparsed source text.

### Records

The model includes record size/alignment, field offsets, field sizes, record kind, packing, anonymous nesting, and bitfield storage/bit positions. Structs and unions are generated from those facts. Sequential layouts are used only when managed layout reproduces the native result; explicit layouts, fixed buffers, and generated unmanaged inline-array storage cover appropriate alternatives.

Record type identity is canonical within a binding assembly/profile. Multiple include destinations reference the same underlying generated type so values can move between the APIs of different headers. Functions/constants stay in the requested classes; a deterministic generated type container avoids structurally equal but incompatible duplicate C# types. Naming and visibility of that container are part of the versioned API.

Bitfields use verified storage units and mask/shift accessors with correct signedness and endianness. Flexible arrays and incomplete arrays expose checked pointer/span accessors that require a caller-provided valid length; they never imply a managed allocation size or ownership. Opaque forward declarations get pointer-only representations. Record pointers are typed when their definitions are supported, rather than universally erased to `void*`.

Record layout correctness does not prove aggregate **calling ABI** correctness. By-value parameters and returns, homogeneous aggregates, packed/over-aligned records, and unions require runtime/backend conformance checks. Unsupported combinations use an explicit fixed-signature C shim or a diagnostic. Arbitrary `Pack`/`Size` values must not conceal an unsupported managed alignment requirement.

### Functions and callbacks

Emit exact entry-point names, target calling conventions, blittable parameter/return types, and pointer depth. Functions with `const char*` parameters or results additionally get wrappers that convert .NET strings to and from NUL-terminated UTF-8 around the raw import; returned strings are copied and never freed. Do not add bool marshaling, array ownership, or last-error behavior without an API-specific contract. Library error returns are not automatically OS last-error values.

A `[SetLastError]` declaration is that contract. The method clears the system error, calls the blittable import, captures the error before any other work, and publishes it as the last P/Invoke error after releasing converted strings. This is the sequence `LibraryImport` generates; `DllImport.SetLastError` is not used, since the runtime rejects it in assemblies with `DisableRuntimeMarshalling`.

Callbacks use typed `delegate* unmanaged[...]` signatures when supported. Managed callback implementations use AOT-compatible unmanaged entry points, explicit state handles, and documented lifetime requirements. Exceptions cannot unwind through native frames. Caller-owned buffers and callback state must remain alive until native callbacks are finished, including cancellation and close races.

Variadic calls are not represented by a guessed signature, and .NET has no portable variadic P/Invoke. Each declared call is instead lowered by the parser to a private fixed-signature import whose parameters place every argument where the target's variadic calling convention does; the generated method converts its parameters to the import's slots, and the generator renders slots without ABI knowledge:

| Convention | Lowering |
| --- | --- |
| AAPCS64 (Linux, Android) | Variadic arguments are passed as named ones. |
| x86-64 System V (Linux, Android) | Integer and pointer arguments as named ones. The caller must also set `%al` to an upper bound of the vector registers used, which a .NET call does not; GCC and Clang prologues test it only to decide whether to spill the vector registers, so floating-point variadic arguments are rejected. |
| Apple ARM64 | Every variadic argument occupies an 8-byte stack slot. Dummy integer and floating-point arguments exhaust the registers of each class that the variadic arguments use, which are then widened to 8 bytes. |
| Windows x64 | The callee reads floating-point variadic arguments from the home slots of the integer registers, so they are passed as bit patterns. |
| Windows ARM64 | Variadic functions use no floating-point registers, for named arguments too, so every floating-point argument is passed as a bit pattern. |
| Emscripten wasm32 | The variadic arguments are stored at their natural alignment in an 8-byte-aligned buffer, whose address is an extra last parameter. Every call of a function has the same import signature, as the SDK's import table requires one signature per native symbol. |

By-value records are not variadic arguments, and are rejected as fixed parameters where named records of variadic functions are assigned differently (Apple and Windows ARM64). `va_list` parameters of non-variadic functions are lowered as pointers where the target passes them by reference. Header-only functions need an explicit C wrapper to become callable exports. Hand-written ownership/error adapters stay above the raw layer; raw generation does not schedule calls or make blocking APIs asynchronous.

## Macro evaluation

Use the final preprocessor state for each translation unit: definitions, undefinitions, redefinitions, conditional compilation, and source provenance all matter. Function-like and object-like macros remain distinct.

Evaluate expressions with the target compiler, preserving the expression's C type before any artificial enum or initializer conversion. This covers integer promotions, suffixes, casts, `sizeof`, shifts, signed overflow diagnostics, feature macros, and aliases to enum values. Do not evaluate C expressions using C# arithmetic or by running a target executable on the host.

Integer and enum-compatible values become `const` members. Floating-point values preserve their exact target representation, including special values and signed zero where expressible. Valid text constants can expose `const string`; exact narrow-string bytes and terminator/length semantics can also use static UTF-8 byte-span members. Supported aggregate values, such as compound-literal rational or color constants, become typed static members instead of invalid C# constants.

Unrepresentable values, relocatable addresses, compiler-dependent extensions, or macros with side effects get explicit diagnostics/classification. A partial parser AST after a constant-evaluation error cannot be accepted as a different, valid value. Production needs an evaluator that returns the typed value and diagnostics for the whole expression, not the first constant-looking child node.

## Dynamic and static linkage

### Dynamic mode

By default, generated imports use the discovered versioned SONAME, DLL filename, or platform module identity. Native assets are copied/published through existing SDK/NuGet mechanisms. Load path handling follows application security policy; do not introduce a current-directory search fallback.

An application-specific `DllImportResolver` can support explicit system or bundled library locations. Such integration is optional, desktop/mobile-specific, initialized once, and AOT-compatible. It cannot depend on a particular reflective type scan or change the generated ABI profile.

Version APIs can provide an early scalar-only compatibility check before record access. Matching a version number or export set alone does not prove the entire native build's ABI. Packaged deployment relies on the selected binary/header build identities and publication checks; system providers require an explicit compatibility policy and native conformance evidence.

### NativeAOT static mode

`NativeBindingsStatic=true` selects implementation archives and a direct import token, normally `__Internal` or an application-selected value. The SDK registers matching `DirectPInvoke`/`DirectPInvokeList` entries and validates attribute overrides against the final import plan. Existing compatible application entries are reused. With SDK management disabled, missing entries are an error.

`DirectPInvoke` controls call lowering; it does not supply object code. The selected archives must also reach the native link as inputs, with their transitive dependencies and the necessary ordering/group/retention options. Package providers supply them through the package's targets. For providers without package targets, the executable collects the link plans of every referenced binding owner and merges them into one ordered input list, so a dependency linked statically by one owner satisfies the others. A successful managed build does not establish that a publish can link. `__Internal` is a conventional token here, not proof that an arbitrary runtime will find the symbols.

Keep dynamic module names, direct import tokens, and physical archive names separate in the model. One static token can cover several archive providers. A COFF DLL import library is not a static implementation. Archive symbol scanning works without a corresponding shared library in production.

Link plans account for cyclic archives, weak symbols, dead stripping, LTO/bitcode compatibility, required force-load/whole-archive scopes, system libraries, C++ runtime dependencies, and platform frameworks. Avoid blanket whole-archive settings that retain every component and dependency. Check the final image for unexpected dynamic dependencies on the statically linked libraries and accidental build-tool payloads.

Static linkage of one library does not imply a fully static libc, graphics stack, or application. Distribution and license requirements apply to the selected native build and linkage mode.

### WebAssembly and Apple AOT

WebAssembly uses the SDK's `NativeFileReference` and native import-table/link pipeline; it is not the NativeAOT `DirectPInvoke` pipeline. A native archive can participate in a browser interpreter build as well as an AOT build when native linking is enabled. Use the selected workload's module/import-name contract and verify generated signatures in that runtime.

Select the exact Emscripten sysroot/toolchain and static flavor matching the .NET workload, threads, SIMD, and memory model. Wasm32 is not a generic desktop 32-bit ABI, and WASI is not an automatic substitute for Emscripten. Function-pointer tables, `i64` lowering, structure-return conventions, archive bitcode, and callback support require their own conformance checks.

Apple NativeAOT uses its corresponding native link inputs. Mono/iOS AOT uses the platform SDK's native-reference mechanisms and applicable module-name/retention rules. Device and simulator profiles are distinct. These backends share the normalized model but have separate link adapters and acceptance gates.

## Windows MSVC support

Windows profiles include the MSVC-compatible target triple, compiler compatibility version, Windows SDK/UCRT identity, architecture, CRT linkage, deployment minimums, and packing/enum options. Native headers requiring Microsoft extensions are parsed in C mode with the required extensions enabled.

LLP64 widths, 16-bit `wchar_t`, bitfield allocation, anonymous unions, alignment directives, and aggregate calls are validated against a matching native compiler. Win32 x86 calling convention decorations need explicit support if that target is introduced. The x64 calling convention does not justify treating all future Windows targets identically.

MinGW-built DLLs and MSVC-built archives are different profiles even if both use `win-x64`. Static archives and their CRT/system dependencies must be link-compatible with the .NET native toolchain. Windows SDK headers are obtained through a supported installed SDK or an authorized sysroot distribution; native NuGets cannot assume unrestricted SDK header redistribution.

## Repository integration

A binding owner is the project that enables generation and owns the generated native types and its per-class imports. Code that depends on those layouts, including shared projects compiled into several heads, compiles for the same selection, so the selection propagates from application heads through their project references as global properties.

Only target properties propagate: runtime, linkage, import emission and name, WebAssembly threading, deployment and API levels, and toolchain locations. Providers, profiles, and the type namespace describe one library and stay with the project that configures them, so a head that binds one library never redirects another library's binding owner to its provider. A repository that configures several projects alike uses `NativeBindingsPolicy`, imported by every project once its runtime is known.

Project outputs and intermediate paths include the selection early enough for restore, compilation, generators, and native linkage. Builds for two selections cannot share a binding-dependent reference assembly. Platform-neutral contract projects remain independent of generated native types. Shared APIs exposing those types require a caller audit and selection-consistent rebuilds.

NuGet restore evaluates each project with its own global properties, before the package's build files are imported and without the properties a referencing project passes. Package and project references therefore depend only on restore-visible properties. A binding owner whose native package is needed only for some selections references it under a restore-visible condition, or uses the package from the global packages folder when another project restores it. NuGet references do not flow backward from an executable to a referenced library.

## Determinism and incremental builds

Cache native extraction using content hashes of requests, selected asset manifests, actual header dependencies, native binaries/indexes, ordered compiler arguments, sysroot identity, and tool/schema versions. Include transitive headers from compiler dependency information, including changes that affect conditional includes. A hash of the root header alone is insufficient.

The model uses canonical typed records with stable ordering, logical package paths, source provenance, and separate diagnostics. Preserve order where it affects include or link behavior. Avoid timestamps and machine-specific absolute paths in generated C# or reusable package models. Writes are atomic and leave unchanged outputs untouched.

Use per-profile locks and isolated temporary work directories. Cancellation or a failed extraction must not leave a valid-looking partial model or reuse a stale success. Cache validation includes model/profile compatibility, not only file existence. Bound native parser concurrency and never share libclang translation units across compiler requests.

Design-time generation consumes the last model with a matching fingerprint or a package-provided compatible model. A missing/stale model produces an actionable diagnostic; it does not launch heavyweight native parsing repeatedly on editor keystrokes or substitute another target's model. Ordinary builds can refresh the model. Multi-target outer builds only route work to target-specific inner builds.

## Diagnostics and coverage

Diagnostics identify the C# Include location, native declaration/header location, selected profile, relevant packages/assets, and a concrete corrective action. Retain full native diagnostics and tool crash details in the build report.

Required categories include invalid attribute usage, missing headers/sysroot, unsupported host/target, profile/hash mismatch, unsupported type/layout/calling ABI, constant-evaluation failure, missing/ambiguous provider, conflicting declarations, import/direct-link mismatch, incompatible archive/bitcode, missing link dependency, and stale design-time model.

The report records each input declaration's disposition, canonical signature, lowered types, required layouts, provider, import token, exclusions/overrides, and fingerprints. It also records unbound exports and feature-gated APIs. Production strict mode rejects unexplained omissions of callable declarations. Non-value macros and non-exported inline helpers remain explicitly classified rather than counted as generated API coverage.

The manifest currently records each excluded declaration with its kind and reason, and the complete libclang diagnostics of each translation unit are kept beside it.

## Verification and release gates

The conformance suite is organized around target ABI and backend, with small native witnesses compiled from the same headers and options. Host parsing success alone is not acceptance.

| Gate | Required evidence |
| --- | --- |
| Constants | Compare signed/unsigned boundaries, aliases, casts, shifts, `sizeof`, configuration values, strings/floats, and unsupported macro diagnostics with the native frontend. |
| Layout | Native `sizeof`, alignment, and field offsets agree for all emitted records; cover unions, arrays, bitfields, packing, flexible tails, and the fields consumers access directly. |
| Calls | Scalar widths, pointers/pointer-to-pointer, bool storage, callbacks, and by-value arguments/returns round-trip through native witness functions. |
| Providers | Duplicate exports, missing exports, symbol versions, forwarded exports, import libraries, static-only archives, and wrong-architecture assets produce the expected result. |
| Build isolation | Clean/incremental/design-time and concurrent cross-profile builds have correct cache invalidation and identical semantic output. |
| Linkage | JIT dynamic, NativeAOT dynamic, NativeAOT static, and platform AOT/native-link backends run representative calls; inspect resulting dependencies. |
| Tool distribution | Supported host packages load the pinned frontend without requiring unrelated machine configuration; target assets never execute on the host. |
| Failure behavior | Native tool crashes, malformed metadata, cancellation, missing SDKs, and stale models fail with complete diagnostics and no partial success. |

Target coverage includes every shipped runtime, with each WebAssembly threading model in its actual host configuration. Do not infer ARM64 or browser safety from Linux x64 results. Consumers validate the records and calls their code uses with the real libraries; evidence stays in CI records or ignored artifacts, not machine-specific repository documentation.

## Remaining work

- **Request collection.** Resolve `[Include]` arguments semantically with the consumer's references and constants; the collector currently accepts literal attribute syntax under the active conditional symbols.
- **Object formats.** Structured Mach-O and archive readers, ELF symbol versions, PE forwarders and ordinals, Mach-O re-exports, and checks of declared Mach-O install names.
- **Controls and coverage.** The planned controls, strict mode, and the complete per-declaration report, including unbound exports.
- **Link plans.** Structured link requirements in package manifests, cyclic archive groups, and retention rules. System providers currently link the archives and flags that `pkg-config --static --libs` reports.
- **Caching.** Content-addressed extraction caching and package-provided models or symbol indexes. The current fingerprint covers options, requests, the parser, relevant environment variables, and the size and timestamp of libclang and of every header, library, and package file used.
- **Conformance.** Native witnesses for constants, layouts, and calls per target backend, as described by the release gates.
- **Wrappers.** Opt-in fixed-signature C wrappers for function-like macros and for variadic calls the managed lowering rejects, such as floating-point variadic arguments on x86-64 System V.

## Decisions requiring implementation evidence

- Decide whether builds pin one libclang distribution per build host instead of using the target toolchain's or the host's installation, since libclang versions can differ in diagnostics and evaluation details.
- Certify the exact supported .NET calling-ABI matrix for packed records, over-alignment, unions, and callbacks; use explicit shims or exclusions for unsupported cases.
- Select the licensing/distribution strategy for cross-target sysroots, especially MSVC SDK headers.
- Decide which native packages publish precomputed models/symbol indexes and how CI validates them against built assets. This affects distribution size and cold-build work, not the ABI correctness contract.
- Define a system-library compatibility policy for distributions that update a library independently of the application, including when to reject a native version/build before record access.

These are bounded implementation questions. They do not relax the requirements for exact target metadata, unique provider resolution, AOT-safe generated code, or target-specific validation.
