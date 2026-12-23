# LightStudio.NativeBindings

LightStudio.NativeBindings generates C# declarations for the C API of native libraries at build time. A project names C headers with `[Include]` attributes; each build parses those headers for one exact target ABI and emits `DllImport` functions, constants, and blittable native types that are compatible with trimming and NativeAOT.

The package is a build-time development dependency and adds no runtime assemblies. It contains:

- MSBuild files under `build/` that select the binding target of each project, separate its outputs, propagate the selection to referenced projects, and configure native linkage.
- A framework-dependent parser under `tools/parser/`, run by the build's `dotnet` host. It collects `[Include]` requests from the project's C# sources, selects headers and libraries, parses the headers through the libclang C API, inspects the libraries' exports, and writes a binding manifest.
- A Roslyn incremental source generator under `tools/generator/` that turns the manifest into C#.

The binding surface is exported C functions, value macros, enum constants, and the types needed to call them. C++ APIs are outside the surface; a library implemented in C++ is supported when it exposes a C API. [DESIGN.md](DESIGN.md) describes the design contract and its remaining work.

## Setup

Releases are published as GitHub release assets. Add the `.nupkg` to a NuGet feed, such as a local directory listed in `nuget.config`, then reference the package from every project of the build, so each project participates in target selection. With central package management:

```xml
<!-- Directory.Packages.props -->
<ItemGroup>
  <GlobalPackageReference Include="LightStudio.NativeBindings" Version="1.0.0" />
</ItemGroup>
```

Without central package management:

```xml
<!-- Directory.Build.props -->
<ItemGroup>
  <PackageReference Include="LightStudio.NativeBindings" Version="1.0.0" PrivateAssets="all" />
</ItemGroup>
```

Enable generation in the project that owns the declarations and configure a native provider:

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <NativeBindingsEnabled>true</NativeBindingsEnabled>
  <NativeBindingsPkgConfigModules>zlib</NativeBindingsPkgConfigModules>
</PropertyGroup>
```

```csharp
using System.Reflection;
using LightStudio.NativeBindings;

[Include("zlib.h", Access = BindingFlags.Public)]
public static unsafe partial class Zlib;

[Include("errno.h", Macros = ["EAGAIN", "ENOMEM"])]
internal static partial class Errors;
```

`IncludeAttribute`, `VariadicAttribute`, and `SetLastErrorAttribute` are generated into each enabled project. The arguments of `[Include]` and `[Variadic]` must be literals.

| Argument | Behavior |
| --- | --- |
| `Header` | Header path relative to the include roots of the selected provider, with `/` separators. |
| `Class` | Generated nested static partial class that receives the members. Members are added to the annotated type when omitted. |
| `Access` | `BindingFlags.Public` or `BindingFlags.NonPublic` (default, generates private members). Includes sharing a generated class must agree. |
| `ImportName` | Loads the functions of this header from the named module at run time, also in statically linked builds, in place of the module the selected libraries would give them. The named library must provide every affected function. |
| `Macros` | Selects only these macros, evaluated after including the header, wherever they are defined (for example C library macros). No functions or types are generated for such an include. |
| `Prerequisites` | Headers included before this one in its translation unit, for a header that only compiles after its core header, such as a Khronos extension header. They are not requested by this include; their own declarations belong to their own includes. |

The annotated type and all containing types must be non-generic partial classes or structs. Several `[Include]` attributes can target the same type; identical declarations from different headers merge, while conflicting ones are errors.

### Variadic functions

A variadic function is generated for the argument lists that `[Variadic]` attributes declare on a type including its header:

```csharp
[Include("opus/opus.h", Access = BindingFlags.Public)]
[Variadic("opus_encoder_ctl")]                      // opus_encoder_ctl(st, OPUS_RESET_STATE)
[Variadic("opus_encoder_ctl", "opus_int32 value")]  // opus_encoder_ctl(st, OPUS_SET_*(value))
[Variadic("opus_encoder_ctl", "opus_int32 *value")] // opus_encoder_ctl(st, OPUS_GET_*(&value))
public static unsafe partial class Opus;
```

Each declaration generates a method with the function's fixed parameters followed by the declared ones, such as `opus_encoder_ctl(OpusEncoder* st, int request, int value)`.

| Argument | Behavior |
| --- | --- |
| `Function` | The variadic C function, declared by a header that an `[Include]` of the same type requests. |
| `Arguments` | The C types of the variadic arguments in call order, each optionally followed by a parameter name. The target compiler parses them after the header, so typedefs, enums, and record pointers resolve as in a call from C. |
| `Name` | Name of the generated method. It defaults to the function's name, so the declarations of a function are overloads. |

- Arguments follow C's default argument promotions: `float` is passed as `double`, and integers narrower than `int` (including `char`, `_Bool`, and enums with a narrower underlying type) as `int`. Parameters keep the declared type.
- Supported argument types are integers, enums, `float`, `double`, `long double` where it has 64 bits, and pointers. `const char *` arguments take `string?`, like other string parameters. By-value records, `va_list`, and other types are errors.
- The method is generated in every class that receives the function from the type's includes, with their `Access` and `ImportName`. It calls a private import whose parameters reproduce the target's variadic calling convention; calls whose imports take the same parameters share one.

| Target | Variadic arguments |
| --- | --- |
| Linux and Android ARM64 | Passed like named arguments. |
| Linux and Android x64 | Integers and pointers are passed like named arguments. Floating-point arguments are errors: the caller must set `%al` to the number of vector registers used, which .NET calls do not. |
| macOS and iOS ARM64 | Dummy arguments fill the remaining argument registers, so each variadic argument follows on the stack in an 8-byte slot. By-value record parameters are errors. |
| Windows x64 | Floating-point arguments are passed as their bit patterns, which the callee reads from the home slots of the integer registers. |
| Windows ARM64 | Every floating-point argument, fixed or variadic, is passed as its bit pattern in the integer registers and stack slots, as variadic functions use no floating-point registers. By-value record parameters are errors. |
| Browser | Stored in a buffer at their natural alignment, whose address is the import's last parameter. |

A declaration whose function is not a variadic function of the type's headers, whose types do not parse or are unsupported, or whose method conflicts with another member is an `NB2001` error at the attribute. Variadic functions without declarations are excluded.

### Last errors

C headers do not state which functions report errors through the system's last error, so `[SetLastError]` declares them by name on a type including their headers:

```csharp
[Include("example/device.h", Access = BindingFlags.Public)]
[Variadic("example_control", "int value")]
[SetLastError("example_open", "example_control")]
public static unsafe partial class Device;
```

```csharp
var device = Device.example_open(path);
if (device < 0)
    throw new Win32Exception(Marshal.GetLastPInvokeError());
```

The methods of a declared function clear the system's last error, call the function, and save the error it leaves for `Marshal.GetLastPInvokeError()`, like `LibraryImport` with `SetLastError = true`. This also works in assemblies with `DisableRuntimeMarshalling`.

- The last error is `GetLastError` on Windows and `errno` elsewhere. The `errno` of the C runtime is not captured on Windows.
- The saved error is meaningful only when the function's own result reports a failure that its documentation ties to the last error. Read it before anything else: other calls, including .NET's own, replace it.
- A declaration applies in every class that receives the function from the type's includes, and to every `[Variadic]` call of a variadic function. Methods of other functions leave the saved error unchanged.
- The raw import of a function that is not variadic is named `__native_<name>` and does not save the error.

A name that is not a function generated from the type's headers for the target is an `NB2001` error at the attribute. Declare functions that only some targets provide under conditional compilation.

### Restore

NuGet restore evaluates each project before the package's build files are available to it, and without the selection that referencing projects pass. Conditions on `PackageReference` and `ProjectReference` items must therefore use properties that restore sees, such as `RuntimeIdentifier`, `TargetFramework`, or the build host's operating system, never `NativeBindingsRuntime` or other properties that the package or a policy computes. A binding owner that uses a native package for some selections references it whenever restore cannot exclude them, or reads the package from `$(NuGetPackageRoot)` when another project of the build restores it.

## What is generated

- **Functions** declared in headers that belong to the selected libraries, with external linkage and a providing library. Each becomes a `DllImport` with the native entry point and calling convention; a function exported by several selected libraries is an error. Functions with `const char*` parameters or results also get a wrapper that converts .NET strings to and from UTF-8; the raw import is then named `__native_<name>`. Variadic functions get a method for each [declared argument list](#variadic-functions), and functions declared with `[SetLastError]` save the [last error](#last-errors).
- **Constants** from enum members and from object-like macros that evaluate to an integer, floating-point, or string constant in the target compiler. The enumerators of an enum without a name or typedef are `int` when every value fits, as in C; the constants of a named enum use its underlying type.
- **Types** in the namespace `NativeBindingsTypeNamespace`: named enums with their underlying type, structs and unions with the native size, alignment, and field offsets (sequential layout only for scalar-only structs whose managed layout reproduces them, explicit layout otherwise), fixed arrays (`NativeArray_<element>_<length>` with checked indexers), bitfield accessor properties, flexible array member pointers, and empty opaque structs for records that are incomplete or belong to other libraries. A project that references an assembly already containing a type with the same name reuses it, so types from one binding owner flow through its consumers.

Scalar types follow the target ABI: `size_t` and `uintptr_t` lower to `nuint`, `ptrdiff_t`, `intptr_t`, and `ssize_t` to `nint`, C `long` to the target's width, `char` and `_Bool` to `byte`, and function pointer fields to typed `delegate* unmanaged` pointers. Function pointer parameters lower to `void*`.

Unsupported declarations are not guessed. The manifest records each one as an `<excluded>` entry with its kind and reason. Excluded are: variadic functions without `[Variadic]` declarations, header-only inline functions, functions without prototypes or without a providing library, exported variables, function-like macros, macros that are not constant expressions, records passed by value without sequential layout, `va_list` passed by value, `long double` wider than 64 bits, and other types without a verified C# representation.

### Header ownership

Each request is parsed in its own translation unit. Declarations are generated from the headers that belong to the selected libraries, never from the C runtime or platform SDK:

- A requested header inside a provider include root makes that whole root owned, unless the compiler treats the directory as a system directory.
- In a system directory (for example `/usr/include`), a request owns only its own top-level directory, or the header file itself when it has none. Headers that owned headers include with quoted includes are owned as well, which covers umbrella headers that include their siblings.
- Types from other headers that appear in owned declarations are emitted as opaque types when referenced through pointers.

## Native providers

Every binding owner uses exactly one provider. Provider properties belong to the project that sets them and do not reach referenced projects; set them in each binding owner, or once for a repository in a [policy](#target-selection-and-output-separation).

| Provider | Configuration | Targets |
| --- | --- | --- |
| Native package | `NativeBindingsPackageDirectory`, optionally `NativeBindingsProfile` | Any supported target, including cross-compilation. |
| pkg-config | `NativeBindingsPkgConfigModules` (semicolon-separated); `NativeBindingsPkgConfig` selects the executable, defaulting to `PKG_CONFIG` or `pkg-config` | The build host's own runtime. |
| Explicit directories | `NativeBindingsIncludeDirectory`, `NativeBindingsLibraryDirectory`, `NativeBindingsLibraries` (semicolon-separated library names without `lib` prefix or extension) | The build host's own runtime. |
| Android NDK | `NativeBindingsNdkLibraries` (semicolon-separated platform library names without `lib` prefix or extension), `NativeBindingsAndroidApiLevel` | Android runtimes; the platform libraries of the NDK sysroot. |

With pkg-config, explicit include directories, library directories, or library names replace the corresponding pkg-config results. System providers resolve `lib<name>.so` (Linux) or `lib<name>.dylib` (macOS) for dynamic linkage, and `lib<name>.a` for static linkage.

The Android NDK provider parses the sysroot headers of the target API level, which defaults to the major part of `SupportedOSPlatformVersion`, and reads the exports of the sysroot's stub libraries (`lib<name>.so`). Those headers are system headers, so each request owns its top-level directory, such as `aaudio/` or `android/`. The provider takes precedence over `NativeBindingsPackageDirectory`. Libraries whose exports overlap (`android` and `nativewindow`, or `GLESv2` and `GLESv3`) cannot be selected together.

### Package manifest

A native package provides `native-bindings/manifest.json` at its root. The parser reads these fields:

```json
{
  "schemaVersion": 1,
  "profiles": {
    "android-arm64": {
      "abi": {
        "runtimeIdentifier": "android-arm64",
        "triple": "aarch64-unknown-linux-android35",
        "endianness": "little",
        "pointerSize": 8,
        "longSize": 8
      },
      "includeRoots": ["native-bindings/profiles/android-arm64/include"],
      "defines": [],
      "undefines": [],
      "headers": [{ "path": "native-bindings/profiles/android-arm64/include/example.h", "sha256": "..." }],
      "libraries": [
        {
          "path": "static/android-arm64/libexample.a",
          "sha256": "...",
          "role": "implementation-archive",
          "runtimeIdentity": null
        }
      ],
      "wasm": null
    }
  }
}
```

- `schemaVersion` must be `1`.
- A profile matches when its runtime identifier is the target's and it provides libraries of the needed role: `shared` for dynamic linkage, `implementation-archive` for static linkage. For `browser-wasm`, its `wasm.threads` must also equal `NativeBindingsWasmThreads`; when several such profiles remain, the one whose `wasm.emscriptenVersion` equals the version of the selected Emscripten sysroot is used, then one of the same major version. The matching profile is selected automatically when exactly one remains. Otherwise set `NativeBindingsProfile`, which must match the runtime, role, and threading model as well.
- `runtimeIdentity` is the identity a shared library is loaded by. It is checked against the ELF `DT_SONAME` or the PE export name. Mach-O libraries are identified by their install name, and copies that share an install name are one provider.
- All paths are package-relative and must stay inside the package. Every listed header and library is verified against its SHA-256 hash before use.
- Browser profiles can set `"simd": "simd128"` and `"threads": true` in `wasm`, which add `-msimd128` and `-pthread` to the compiler arguments.
- The package's own MSBuild targets remain responsible for deploying shared libraries and adding static link inputs.

## Target selection and output separation

`NativeBindingsRuntime` is the runtime identifier the bindings are generated for. It defaults to `RuntimeIdentifier`, then the first entry of `RuntimeIdentifiers`, then the host operating system combined with the `x64` or `ARM64` `Platform`/`PlatformTarget`, and finally the SDK's host runtime. For `browser-wasm`, `NativeBindingsWasmThreads` defaults to `WasmEnableThreads`.

The selection of a project is its runtime, a profile when it differs from the runtime, `threads` for multithreaded WebAssembly, `static` for static linkage, and `stubs` when imports are not emitted. The selection targets are imported through `BeforeMicrosoftNETSdkTargets`, after the project file and before the SDK computes output paths; an existing `BeforeMicrosoftNETSdkTargets` file is imported first.

- With the SDK artifacts output layout, `ArtifactsPivots` becomes `<configuration>_<selection>` (plus the target framework in multi-targeted projects), for example `debug_linux-x64` or `release_android-arm64_static`.
- Otherwise the default `OutputPath` and `IntermediateOutputPath` gain a `<configuration>/<selection>/` directory.
- Explicit output paths or `ArtifactsPivots` are left unchanged, and `NativeBindingsSelectionPivots=false` disables separation. Such configurations must separate selections themselves.

The package passes the target of each project to its referenced projects as global properties, including SDK-added transitive references, so layout-dependent code compiles once per selection and never against another target's types or constants. The target consists of the runtime, linkage, import emission, import name, WebAssembly threading, deployment target, Android API level, and toolchain properties; providers, profiles, and the type namespace are configured per project. Analyzer and other non-reference project references are built for the build host without the selection. Projects that do not use the .NET SDK, such as packaging projects, pass no selection; the projects they reference select their own. Multi-RID outer builds compile against their first runtime; each inner build uses its own.

`NativeBindingsPolicy` names an optional MSBuild file imported during selection, after the runtime is known and before defaults are applied. Repositories use it to choose providers and linkage per runtime in one place, for every project of the build.

## Linkage

| Mode | Imports | Linking |
| --- | --- | --- |
| Dynamic (default) | Module names are the runtime identity of the library exporting each function: ELF `DT_SONAME`, Mach-O install name, or PE DLL file name. | Libraries are loaded at run time; deploying them is the responsibility of the application or package. |
| Static NativeAOT (`NativeBindingsStatic=true`) | One import token, `__Internal` by default or `NativeBindingsImportName`. | Executables register the token as `DirectPInvoke` and must use `PublishAot=true`, except on iOS, where the platform SDK links native archives into every build. Package providers supply link inputs through their own targets. System and Android NDK providers are linked by the executable for its own bindings and those of every project it references, as described below. |
| Browser (`browser-wasm`, always static) | The archive name without `lib` prefix and extension, as registered by the WebAssembly SDK's native linking. | Archives are linked through `NativeFileReference` by the package. |

For system providers, the executable adds the selected archives and the dependencies from `pkg-config --static --libs` of every binding owner as `NativeLibrary` link inputs. Each owner lists its archives before their dependencies. A dependency that another owner links statically uses that owner's archive, and an input needed by several owners is linked once, after every owner that needs it. Android NDK libraries stay shared objects of the platform; the executable adds their sysroot stubs of `NativeBindingsAndroidApiLevel` (`lib<name>.so` of the NDK that the Android SDK uses, otherwise of `AndroidNdkDirectory` or `NativeBindingsNdkDirectory`) as `NativeLibrary` files, so direct calls resolve against the stubs of the target API level. The .NET 11 Android SDK links NativeAOT libraries without `NativeSystemLibrary` items, and earlier SDKs search only the API 21 stubs; the linker uses the first library of each soname, so these stubs take precedence over the SDK's own.

`NativeBindingsEmitImports=false` generates the same API with members that throw `PlatformNotSupportedException` instead of calling native code, for builds that must compile shared code without linking the libraries.

## Properties

Properties marked as target properties reach referenced projects; the others apply to the project that sets them.

| Property | Default | Purpose |
| --- | --- | --- |
| `NativeBindingsEnabled` | `false` | Generates bindings for the project's `[Include]` attributes. |
| `NativeBindingsRuntime` | Inferred | Target property. Target runtime identifier. |
| `NativeBindingsStatic` | `false`; `true` for `browser-wasm` | Target property. Static linkage. |
| `NativeBindingsImportName` | `__Internal` when statically linked | Target property. Import token of static NativeAOT linkage. |
| `NativeBindingsEmitImports` | `true` | Target property. `false` generates throwing stubs. |
| `NativeBindingsWasmThreads` | `browser-wasm`: `WasmEnableThreads` | Target property. Threading model of WebAssembly profiles. |
| `NativeBindingsDeploymentTarget` | iOS: `SupportedOSPlatformVersion` | Target property. Apple deployment version; otherwise 11.0 for macOS and 15.0 for iOS. |
| `NativeBindingsAndroidApiLevel` | Android: major part of `SupportedOSPlatformVersion` | Target property. API level of the NDK sysroot headers and stub libraries. |
| `NativeBindingsClang`, `NativeBindingsLibClang`, `NativeBindingsSymbolTool`, `NativeBindingsSysroot` | Discovered; `browser-wasm`: the wasm workload's Emscripten toolchain | Target properties. Target compiler, libclang library, `nm`-compatible symbol tool, and sysroot. |
| `NativeBindingsNdkDirectory` | Discovered | Target property. Android NDK; also read from `AndroidNdkDirectory`, `ANDROID_NDK_ROOT`, and `ANDROID_NDK_HOME`. |
| `NativeBindingsProfile` | Automatic | Package profile name. |
| `NativeBindingsTypeNamespace` | `LightStudio.NativeBindings.Types` | Namespace of generated types. |
| `NativeBindingsPackageDirectory` | | Native package root. |
| `NativeBindingsPkgConfigModules`, `NativeBindingsPkgConfig` | | pkg-config provider. |
| `NativeBindingsIncludeDirectory`, `NativeBindingsLibraryDirectory`, `NativeBindingsLibraries` | | Explicit system provider, or overrides of pkg-config results. |
| `NativeBindingsNdkLibraries` | | Android NDK provider: platform libraries of the sysroot. |
| `NativeBindingsCompilerArgument` items | | Additional compiler arguments, such as `-D` definitions. |
| `NativeBindingsPolicy` | | MSBuild file imported during selection. |
| `NativeBindingsSelectionPivots` | `true` | `false` disables output separation. |

## Build prerequisites

All build hosts need:

- A .NET SDK that can run .NET 10 applications; the parser runs on the SDK's `dotnet` host, and the generator runs in the compiler.
- A libclang shared library for the architecture of that `dotnet` process. The parser loads `NativeBindingsLibClang` when set, then the libclang beside the target toolchain's Clang, then the build host's installations. It passes the libclang's builtin header directory explicitly.
- The .NET workload of the target platform (`android`, `ios`, or `wasm-tools`) and the target's usual .NET native build prerequisites, such as the NativeAOT linker toolchain.

| Build host | Target | Additional requirements |
| --- | --- | --- |
| Linux | Linux (host architecture), dynamic | `pkg-config` and the development packages of the libraries: headers, `.pc` files, and `lib<name>.so` links. libclang from the distribution, for example `libclang-dev` on Debian and Ubuntu or `clang-devel` on Fedora. |
| Linux | Linux, static NativeAOT | Additionally the static archives of the libraries and of every dependency listed by `pkg-config --static --libs`, and `llvm-nm` or `nm`. |
| Linux | Linux native package profile | Clang on `PATH` or `NativeBindingsClang`, and for static profiles `llvm-nm` or `nm`; other architectures also need `NativeBindingsSysroot`. |
| Linux | Flatpak | Build inside the Flatpak SDK with its development files, and add an LLVM SDK extension (for example `org.freedesktop.Sdk.Extension.llvm22`) whose `bin` directory is on `PATH` to provide libclang. |
| Linux | Android | Android SDK with an NDK; the NDK provides libclang, `llvm-nm`, and the sysroot. The NDK ships x86_64 host binaries only: on other hosts, also install a host libclang and set `NativeBindingsSymbolTool` to a host `llvm-nm`. |
| Linux | Browser | `wasm-tools` workload (Emscripten Clang, `llvm-nm`, and sysroot) and a host libclang, since the workload has none. |
| macOS | macOS, iOS, iOS simulator | Xcode with its command-line tools; `xcrun` provides libclang, Clang, `nm`, `otool`, and the SDKs. The `ios` workload must match the Xcode version. |
| macOS | Android | Android SDK with an NDK. |
| macOS | Browser | `wasm-tools` workload; Xcode provides libclang. |
| Windows x64 or ARM64 | Windows x64 or ARM64 | Visual Studio or Build Tools with the "Desktop development with C++" workload (MSVC and a Windows SDK), plus the MSVC build tools of each target architecture for NativeAOT linking. LLVM for the host architecture with `clang.exe`, `libclang.dll`, and `llvm-nm.exe` (static profiles), for example from `winget install --id LLVM.LLVM --exact`. The parser searches `PATH`, `%ProgramFiles%\LLVM`, and the Visual Studio LLVM toolset. |

Android SDK discovery accepts `AndroidSdkDirectory`, `ANDROID_HOME`, and `ANDROID_SDK_ROOT`, then searches for `adb` on `PATH` and checks standard installation locations. Within each SDK, NDK discovery compares `Pkg.Revision` in `source.properties` across `ndk/*` and `ndk-bundle`, selecting the newest installed LLVM toolchain. Explicit NDK settings take precedence over discovery.

Windows targets require a Windows build host and Apple targets a macOS build host. Targets other than the build host's own runtime require a native package profile. System providers on macOS, such as Homebrew libraries found through pkg-config, serve only the host runtime.

## Outputs and diagnostics

The parser writes to `$(IntermediateOutputPath)nativebindings/`:

- `bindings.nativebindings.xml`: the manifest consumed by the generator. It records the target triple, pointer width, provider, linkage, generated declarations, and exclusions.
- `bindings.nativebindings.xml.fingerprint`: the inputs of the last generation. The parser skips work when options, requests, the parser itself, relevant environment variables, libclang, and every header, library, and package file it used are unchanged.
- `*.c` and `*.c.diagnostics.txt`: the translation unit of each request and the complete libclang diagnostics.

Design-time builds do not run the parser; they use the existing manifest. Parser errors are reported as `NB1001` with details from the failing tool or exception. Generator errors (invalid attribute usage, manifests from another runtime, unavailable requested macros, conflicting declarations) are reported as `NB2001` at the annotated type, and those of `[Variadic]` and `[SetLastError]` declarations at the attribute.

## Build and publish

```bash
dotnet pack package/native-bindings/LightStudio.NativeBindings.csproj -c Release -o artifacts/packages
```

Push a tag named `native-bindings-v<package-version>` to build the package and publish a GitHub release with it attached. Manual dispatch of the workflow builds the package with the given version and publishes a release only with `publish=true`.
