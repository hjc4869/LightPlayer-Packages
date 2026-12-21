# LightStudio.Zstd

[Zstandard](https://facebook.github.io/zstd/) (zstd) 1.6.0 compression native libraries for .NET on Android, Windows, macOS, iOS and the browser, with exact-build C headers and [NativeBindings](../native-bindings/README.md) profiles. The package is built from the `v1.6.0` tag (`916e8e70b33317d469a41ee837e47317807815c8`) of the repository's `zstd` submodule. Linux applications use the libzstd of their distribution or Flatpak runtime, for example through the NativeBindings pkg-config provider with the `libzstd` module.

## Runtimes

| Runtime | Linking | Location in the package |
| --- | --- | --- |
| `android-arm64`, `android-x64` | Shared (`libzstd.so`) | `runtimes/android-<arch>/native` |
| `android-arm64`, `android-x64` | Static (`libzstd.a`, NativeAOT opt-in) | `static/android-<arch>` |
| `win-x64`, `win-arm64` | Shared (`zstd.dll`) | `runtimes/win-<arch>/native` |
| `win-x64`, `win-arm64` | Static (`zstd.lib`, NativeAOT opt-in) | `static/win-<arch>` |
| `osx-arm64` | Shared (`libzstd.dylib`) | `runtimes/osx-arm64/native` |
| `osx-arm64` | Static (`libzstd.a`, NativeAOT opt-in) | `static/osx-arm64` |
| `ios-arm64` | Static (`libzstd.a`, device) | `runtimes/ios-arm64/native` |
| `iossimulator-arm64` | Static (`libzstd.a`, ARM64 simulator) | `runtimes/iossimulator-arm64/native` |
| `browser-wasm`, single-threaded | Static (`libzstd.a`) | `static/wasm-em3`, `static/wasm-em6` |
| `browser-wasm`, multithreaded | Static (`libzstd.a`) | `static/wasm-mt-em3`, `static/wasm-mt-em6` |

The libraries contain compression, decompression and the dictionary builder. Multithreaded compression (`ZSTD_c_nbWorkers`) is enabled everywhere except in the single-threaded browser archives; decoding of the pre-1.0 legacy formats is not. The shared libraries export the stable and the experimental API and nothing else.

- Windows builds use clang-cl with the MSVC ABI and the static C runtime (`/MT`). `zstd.dll` imports only `KERNEL32.dll`.
- macOS libraries target macOS 11.0; `libzstd.dylib` has the install name `@rpath/libzstd.dylib`. iOS archives target iOS 15.0.
- Android libraries target API 21 with NDK r28c and 16 KB page alignment.
- Browser archives are built with Emscripten 3.1.69 (`em3`) and 6.0.2 (`em6`) and `-msimd128`; the multithreaded archives also use `-pthread`.

`build-info/<profile>.txt` records the upstream revision, toolchain and CMake configuration of each build.

## NativeBindings

Reference [LightStudio.NativeBindings](../native-bindings/README.md) as its README describes, and configure this package as the provider of the binding owner:

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <NativeBindingsEnabled>true</NativeBindingsEnabled>
  <NativeBindingsPackageDirectory>$(LightStudioZstdPackageRoot)</NativeBindingsPackageDirectory>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="LightStudio.Zstd" Version="1.6.0" />
</ItemGroup>
```

```csharp
using System.Reflection;
using LightStudio.NativeBindings;

[Include("zstd.h", Access = BindingFlags.Public)]
[Include("zdict.h", Access = BindingFlags.Public)]
public static unsafe partial class Zstd;
```

The profiles are `android-arm64`, `android-x64`, `win-x64`, `win-arm64`, `osx-arm64`, `ios-arm64`, `iossimulator-arm64`, `browser-wasm-em3`, `browser-wasm-mt-em3`, `browser-wasm-em6` and `browser-wasm-mt-em6`; the runtime, `NativeBindingsStatic`, the threading model and the Emscripten version select one automatically. They contain `zstd.h`, `zdict.h` and `zstd_errors.h` under `native-bindings/profiles/<profile>/include/` and record `libzstd.pc` and the CMake options of the build. Shared imports load `zstd.dll`, `libzstd.dylib` or `libzstd.so`.

The experimental API (advanced parameters, sequences, frame headers) is declared only with `ZSTD_STATIC_LINKING_ONLY` (`ZDICT_STATIC_LINKING_ONLY` for `zdict.h`). Add the definition to the binding owner to generate it for both linkages:

```xml
<ItemGroup>
  <NativeBindingsCompilerArgument Include="-DZSTD_STATIC_LINKING_ONLY" />
</ItemGroup>
```

## Static linking with native AOT

```xml
<PropertyGroup>
  <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  <PublishAot>true</PublishAot>
  <EnableStaticZstd>true</EnableStaticZstd>
  <NativeBindingsStatic>true</NativeBindingsStatic>
</PropertyGroup>
<ItemGroup>
  <DirectPInvoke Include="__Internal" />
</ItemGroup>
```

`EnableStaticZstd=true` with `PublishAot=true` links the archive for `win-x64`, `win-arm64`, `osx-arm64`, `android-arm64` and `android-x64` and removes the shared library from the publish output. The archive needs no further system libraries.

iOS always links the static archive. Browser builds link the archive of the target's threading model and Emscripten generation through `NativeFileReference`: `WasmEnableThreads=true` selects `wasm-mt-*`, and target frameworks through .NET 10 use `em3` while .NET 11 and later use `em6`.

.NET 11 and later include their own zstd in `System.IO.Compression.Native`. Shared imports name this package's library and are unaffected. Static NativeAOT and browser links read this package's archive before the runtime's libraries, so the application's `ZSTD_` calls resolve to this package's build. On iOS, where `System.IO.Compression.Native` is a framework that exports zstd, the package loads its whole archive into the application so that its definitions take precedence.

## Build and publish

[`scripts/build-native-library.sh`](../../scripts/build-native-library.sh) builds one RID per invocation and stages it under `artifacts/zstd-<rid>` (`artifacts/zstd-browser-wasm[-mt]-em<major>` for the browser):

```bash
git submodule update --init --depth 1 -- zstd
bash scripts/build-native-library.sh zstd android-arm64
dotnet pack package/zstd/LightStudio.Zstd.csproj -c Release -o artifacts/packages
```

The build hosts are those of [LightStudio.SDL3](../sdl3/README.md#build-and-publish), without the Android SDK platform and JDK. Packing validates every profile against the staged headers and libraries and requires all eleven artifacts; `-p:NativeLibraryRuntimeIdentifiers=<rids>` (separated by `%3B` on the command line) packs a local subset under a prerelease version.

[The workflow](../../.github/workflows/zstd.yml) builds every RID and packs the package. Tags named `zstd-v<version>` publish a GitHub release with the package attached; manual dispatch publishes one only with `publish=true`.

## Licensing

Zstandard is dual-licensed under the BSD 3-clause license (`licenses/zstd/LICENSE`) and the GPLv2 (`licenses/zstd/COPYING`). `licenses/Android/NOTICE.toolchain` contains the notices of the NDK toolchain.
