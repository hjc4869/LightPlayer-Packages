# LightStudio.SDL3

[SDL](https://libsdl.org) 3.4.22 native libraries for .NET on Android, Windows, macOS, iOS and the browser, with SDL's Android Java classes, exact-build C headers and [NativeBindings](../native-bindings/README.md) profiles. The package is built from the `release-3.4.22` tag (`4efb4a0d95e8187a77f2574d197e6843e483c5bf`) of the repository's `sdl` submodule with SDL's default subsystems for each platform. Linux applications use the SDL3 of their distribution or Flatpak runtime, for example through the NativeBindings pkg-config provider with the `sdl3` module.

## Runtimes

| Runtime | Linking | Location in the package |
| --- | --- | --- |
| `android-arm64`, `android-x64` | Shared (`libSDL3.so`) | `runtimes/android-<arch>/native` |
| `android-arm64`, `android-x64` | Static (`libSDL3.a`, for native hosts) | `static/android-<arch>` |
| `win-x64`, `win-arm64` | Shared (`SDL3.dll`) | `runtimes/win-<arch>/native` |
| `win-x64`, `win-arm64` | Static (`SDL3.lib`, NativeAOT opt-in) | `static/win-<arch>` |
| `osx-arm64` | Shared (`libSDL3.dylib`) | `runtimes/osx-arm64/native` |
| `osx-arm64` | Static (`libSDL3.a`, NativeAOT opt-in) | `static/osx-arm64` |
| `ios-arm64` | Static (`libSDL3.a`, device) | `runtimes/ios-arm64/native` |
| `iossimulator-arm64` | Static (`libSDL3.a`, ARM64 simulator) | `runtimes/iossimulator-arm64/native` |
| `browser-wasm`, single-threaded | Static (`libSDL3.a`) | `static/wasm-em3`, `static/wasm-em6` |
| `browser-wasm`, multithreaded | Static (`libSDL3.a`) | `static/wasm-mt-em3`, `static/wasm-mt-em6` |

- Windows builds use clang-cl with the MSVC ABI and the static C runtime (`/MT`), as the FFmpeg and Photos Windows builds do. `SDL3.dll` imports only Windows system DLLs.
- macOS libraries target macOS 11.0; `libSDL3.dylib` has the install name `@rpath/libSDL3.dylib`. iOS archives target iOS 15.0.
- Android libraries target API 21 with NDK r28c and 16 KB page alignment. `libSDL3.so` embeds the static LLVM C++ runtime and needs no `libc++_shared.so`.
- Browser archives are built with Emscripten 3.1.69 (`em3`) and 6.0.2 (`em6`) and `-msimd128`; the multithreaded archives also use `-pthread` and SDL's pthread backend.

`build-info/<profile>.txt` records the upstream revision, toolchain, link inputs and CMake configuration of each build.

## NativeBindings

Reference [LightStudio.NativeBindings](../native-bindings/README.md) as its README describes, and configure this package as the provider of the binding owner:

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <NativeBindingsEnabled>true</NativeBindingsEnabled>
  <NativeBindingsPackageDirectory>$(LightStudioSDL3PackageRoot)</NativeBindingsPackageDirectory>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="LightStudio.SDL3" Version="3.4.22" />
</ItemGroup>
```

```csharp
using System.Reflection;
using LightStudio.NativeBindings;

[Include("SDL3/SDL.h", Access = BindingFlags.Public)]
[Include("SDL3/SDL_main.h", Access = BindingFlags.Public)]
public static unsafe partial class Sdl;
```

Each package build has one profile per RID: `android-arm64`, `android-x64`, `win-x64`, `win-arm64`, `osx-arm64`, `ios-arm64` and `iossimulator-arm64`, plus `browser-wasm-em3`, `browser-wasm-mt-em3`, `browser-wasm-em6` and `browser-wasm-mt-em6`. Profiles of RIDs with both linkages provide the shared library and the static archive, so the runtime, `NativeBindingsStatic`, the threading model and the Emscripten version select one automatically. The profiles contain SDL's installed public headers under `native-bindings/profiles/<profile>/include/SDL3/` and record `sdl3.pc`, `SDL_build_config.h` and the CMake options of the build.

Shared imports load `SDL3.dll`, `libSDL3.dylib` or `libSDL3.so`. Applications that do not use SDL's `main` handling call `SDL_SetMainReady` (declared in `SDL3/SDL_main.h`) before `SDL_Init`; iOS requires it.

## Static linking with native AOT

```xml
<PropertyGroup>
  <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  <PublishAot>true</PublishAot>
  <EnableStaticSDL3>true</EnableStaticSDL3>
  <NativeBindingsStatic>true</NativeBindingsStatic>
</PropertyGroup>
<ItemGroup>
  <DirectPInvoke Include="__Internal" />
</ItemGroup>
```

`EnableStaticSDL3=true` with `PublishAot=true` links the archive for `win-x64`, `win-arm64` and `osx-arm64` and removes the shared library from the publish output. It adds `kernel32`, `user32`, `gdi32`, `winmm`, `imm32`, `ole32`, `oleaut32`, `version`, `uuid`, `advapi32`, `setupapi`, `shell32` and `dinput8` on Windows, and SDL's frameworks on macOS (`UniformTypeIdentifiers` and `CoreHaptics` weakly linked).

iOS always links the static archive; the package adds SDL's frameworks to the application. Browser builds link the archive of the target's threading model and Emscripten generation through `NativeFileReference`: `WasmEnableThreads=true` selects `wasm-mt-*`, and target frameworks through .NET 10 use `em3` while .NET 11 and later use `em6`.

## Android

SDL's Android backend uses its Java classes (`org.libsdl.app`). The package adds `android/SDL3.jar` (Java 8 class files) as an `AndroidJavaLibrary` and SDL's R8/ProGuard rules (`android/SDL3.proguard.txt`) as a `ProguardConfiguration` to Android application projects.

`libSDL3.so` registers the native methods of those classes in its `JNI_OnLoad`, which runs when Java loads the library, not when .NET loads it for P/Invoke. An application that does not use `SDLActivity` loads the library through Java and initializes SDL's Java side before calling SDL:

```csharp
Java.Lang.JavaSystem.LoadLibrary("SDL3");
var sdl = JNIEnv.FindClass("org/libsdl/app/SDL");
JNIEnv.CallStaticVoidMethod(sdl, JNIEnv.GetStaticMethodID(sdl, "setupJNI", "()V"));
JNIEnv.CallStaticVoidMethod(sdl, JNIEnv.GetStaticMethodID(sdl, "initialize", "()V"));
JNIEnv.CallStaticVoidMethod(sdl, JNIEnv.GetStaticMethodID(sdl, "setContext", "(Landroid/app/Activity;)V"), new JValue(activity));
```

.NET Android applications, including NativeAOT ones, use `libSDL3.so`. The static archive keeps SDL's `JNI_OnLoad`, which conflicts with the `JNI_OnLoad` of a .NET Android NativeAOT library; it is meant for native hosts that link SDL into their own JNI library, together with `OpenSLES`, `GLESv1_CM`, `GLESv2`, `android`, `log`, `dl`, `m`, `c++_static` and `c++abi`.

## Build and publish

[`scripts/build-native-library.sh`](../../scripts/build-native-library.sh) builds one RID per invocation and stages it under `artifacts/sdl3-<rid>` (`artifacts/sdl3-browser-wasm[-mt]-em<major>` for the browser):

```bash
git submodule update --init --depth 1 -- sdl
bash scripts/build-native-library.sh sdl3 android-arm64
dotnet pack package/sdl3/LightStudio.SDL3.csproj -c Release -o artifacts/packages
```

| RIDs | Build host |
| --- | --- |
| `android-arm64`, `android-x64` | Linux or macOS with CMake, Ninja, `ANDROID_NDK_HOME` (NDK r28c or newer), `ANDROID_HOME` with an installed `platforms;android-*` package, and a JDK (`javac`) for SDL's Java classes. `ANDROID_API_LEVEL` defaults to 21. |
| `win-x64`, `win-arm64` | Windows with Git Bash or MSYS2, started from an MSVC developer environment for the target architecture (`vcvarsall.bat x64` or `amd64_arm64`), CMake, Ninja, Python and LLVM (`clang-cl`, `clang`, `llvm-readobj`). |
| `osx-arm64`, `ios-arm64`, `iossimulator-arm64` | macOS with Xcode, CMake and Ninja. `MACOSX_DEPLOYMENT_TARGET` and `IPHONEOS_DEPLOYMENT_TARGET` default to 11.0 and 15.0. |
| `browser-wasm`, `browser-wasm-mt` | An activated Emscripten 3.x or 6.x SDK, CMake and Ninja; run both RIDs under both SDK generations for a complete package. |

`JOBS` sets the build parallelism and `PYTHON` the Python interpreter (default `python3`). Packing validates every profile against the staged headers and libraries and requires all eleven artifacts; `-p:NativeLibraryRuntimeIdentifiers=<rids>` (separated by `%3B` on the command line) packs a local subset under a prerelease version.

[The workflow](../../.github/workflows/sdl3.yml) builds every RID and packs the package. Tags named `sdl3-v<version>` publish a GitHub release with the package attached; manual dispatch publishes one only with `publish=true`.

## Licensing

SDL is distributed under the zlib license (`licenses/SDL/LICENSE.txt`). The Android libraries embed the LLVM C++ runtime of the NDK, whose notices are in `licenses/Android/NOTICE.toolchain`.
