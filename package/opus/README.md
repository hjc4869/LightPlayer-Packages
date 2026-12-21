# LightStudio.Opus

[Opus](https://opus-codec.org) 1.6.1 audio codec native libraries for .NET on Android, Windows, macOS, iOS and the browser, with exact-build C headers and [NativeBindings](../native-bindings/README.md) profiles. The package is built from the `v1.6.1` tag (`22244de5a79bd1d6d623c32e72bf1954b56235be`) of the repository's `opus` submodule, the source FFmpeg's libopus encoder also uses. Linux applications use the libopus of their distribution or Flatpak runtime, for example through the NativeBindings pkg-config provider with the `opus` module.

## Runtimes

| Runtime | Linking | Location in the package |
| --- | --- | --- |
| `android-arm64`, `android-x64` | Shared (`libopus.so`) | `runtimes/android-<arch>/native` |
| `android-arm64`, `android-x64` | Static (`libopus.a`, NativeAOT opt-in) | `static/android-<arch>` |
| `win-x64`, `win-arm64` | Shared (`opus.dll`) | `runtimes/win-<arch>/native` |
| `win-x64`, `win-arm64` | Static (`opus.lib`, NativeAOT opt-in) | `static/win-<arch>` |
| `osx-arm64` | Shared (`libopus.dylib`) | `runtimes/osx-arm64/native` |
| `osx-arm64` | Static (`libopus.a`, NativeAOT opt-in) | `static/osx-arm64` |
| `ios-arm64` | Static (`libopus.a`, device) | `runtimes/ios-arm64/native` |
| `iossimulator-arm64` | Static (`libopus.a`, ARM64 simulator) | `runtimes/iossimulator-arm64/native` |
| `browser-wasm`, single-threaded | Static (`libopus.a`) | `static/wasm-em3`, `static/wasm-em6` |
| `browser-wasm`, multithreaded | Static (`libopus.a`) | `static/wasm-mt-em3`, `static/wasm-mt-em6` |

All builds are floating-point builds with the float API and Opus' default features; the DRED, OSCE and other deep-learning extensions are not enabled. x64 builds select their SSE4.1 and AVX2 code at run time, ARM64 builds always use NEON, and the browser archives are built without intrinsics.

- Windows builds use clang-cl with the MSVC ABI and the static C runtime (`/MT`). `opus.dll` imports only `KERNEL32.dll`.
- macOS libraries target macOS 11.0; `libopus.dylib` has the install name `@rpath/libopus.dylib`. iOS archives target iOS 15.0.
- Android libraries target API 21 with NDK r28c and 16 KB page alignment.
- Browser archives are built with Emscripten 3.1.69 (`em3`) and 6.0.2 (`em6`) and `-msimd128`; the multithreaded archives also use `-pthread`.

`build-info/<profile>.txt` records the upstream revision, toolchain and CMake configuration of each build.

## NativeBindings

Reference [LightStudio.NativeBindings](../native-bindings/README.md) as its README describes, and configure this package as the provider of the binding owner:

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <NativeBindingsEnabled>true</NativeBindingsEnabled>
  <NativeBindingsPackageDirectory>$(LightStudioOpusPackageRoot)</NativeBindingsPackageDirectory>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="LightStudio.Opus" Version="1.6.1" />
</ItemGroup>
```

```csharp
using System.Reflection;
using LightStudio.NativeBindings;

[Include("opus/opus.h", Access = BindingFlags.Public)]
[Include("opus/opus_multistream.h", Access = BindingFlags.Public)]
[Include("opus/opus_projection.h", Access = BindingFlags.Public)]
[Variadic("opus_encoder_ctl", "opus_int32 value")]
[Variadic("opus_encoder_ctl", "opus_int32 *value")]
public static unsafe partial class Opus;
```

The profiles are `android-arm64`, `android-x64`, `win-x64`, `win-arm64`, `osx-arm64`, `ios-arm64`, `iossimulator-arm64`, `browser-wasm-em3`, `browser-wasm-mt-em3`, `browser-wasm-em6` and `browser-wasm-mt-em6`; the runtime, `NativeBindingsStatic`, the threading model and the Emscripten version select one automatically. They contain the installed headers under `native-bindings/profiles/<profile>/include/opus/` and record `opus.pc` and the CMake options of the build. Shared imports load `opus.dll`, `libopus.dylib` or `libopus.so`.

`opus_encoder_ctl`, `opus_decoder_ctl` and the other `*_ctl` functions are variadic. NativeBindings generates the argument lists that [`[Variadic]`](../native-bindings/README.md#variadic-functions) attributes declare, such as `opus_encoder_ctl(encoder, Opus.OPUS_SET_BITRATE_REQUEST, 64000)` and `opus_encoder_ctl(encoder, Opus.OPUS_GET_BITRATE_REQUEST, &bitrate)` above; the request values are generated as constants.

## Static linking with native AOT

```xml
<PropertyGroup>
  <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  <PublishAot>true</PublishAot>
  <EnableStaticOpus>true</EnableStaticOpus>
  <NativeBindingsStatic>true</NativeBindingsStatic>
</PropertyGroup>
<ItemGroup>
  <DirectPInvoke Include="__Internal" />
</ItemGroup>
```

`EnableStaticOpus=true` with `PublishAot=true` links the archive for `win-x64`, `win-arm64`, `osx-arm64`, `android-arm64` and `android-x64` and removes the shared library from the publish output. The archive needs only `libm`, which every NativeAOT linker of these platforms includes.

iOS always links the static archive. Browser builds link the archive of the target's threading model and Emscripten generation through `NativeFileReference`: `WasmEnableThreads=true` selects `wasm-mt-*`, and target frameworks through .NET 10 use `em3` while .NET 11 and later use `em6`.

## Build and publish

[`scripts/build-native-library.sh`](../../scripts/build-native-library.sh) builds one RID per invocation and stages it under `artifacts/opus-<rid>` (`artifacts/opus-browser-wasm[-mt]-em<major>` for the browser). Opus takes its version from the release tag, so the submodule needs its tags:

```bash
git submodule update --init -- opus
bash scripts/build-native-library.sh opus android-arm64
dotnet pack package/opus/LightStudio.Opus.csproj -c Release -o artifacts/packages
```

The build hosts are those of [LightStudio.SDL3](../sdl3/README.md#build-and-publish), without the Android SDK platform and JDK. Packing validates every profile against the staged headers and libraries and requires all eleven artifacts; `-p:NativeLibraryRuntimeIdentifiers=<rids>` (separated by `%3B` on the command line) packs a local subset under a prerelease version.

[The workflow](../../.github/workflows/opus.yml) builds every RID and packs the package. Tags named `opus-v<version>` publish a GitHub release with the package attached; manual dispatch publishes one only with `publish=true`.

## Licensing

Opus is distributed under the BSD 3-clause license (`licenses/opus/COPYING`); `licenses/opus/LICENSE_PLEASE_READ.txt` describes the codec's patent licenses. `licenses/Android/NOTICE.toolchain` contains the notices of the NDK toolchain.
