# LightStudio.Ffmpeg

FFmpeg 9.1 native libraries for .NET, with AV1 decoding provided by dav1d 1.5.5, JPEG XL encoding and decoding by libjxl 0.13.0 with LCMS2 2.20, and DASH manifest parsing by libxml2 2.15.4.

| Runtime | Linking | Location in the package |
| --- | --- | --- |
| `android-arm64`, `android-x64` | Shared (`.so`) | `runtimes/android-<arch>/native` |
| `android-arm64`, `android-x64` | Static (`.a`, native AOT opt-in) | `static/android-<arch>` |
| `win-x64`, `win-arm64` | Shared (`.dll`) | `runtimes/win-<arch>/native` |
| `win-x64`, `win-arm64` | Static (`.lib`, NativeAOT only) | `static/win-<arch>` |
| `osx-arm64` | Shared (`.dylib`) | `runtimes/osx-arm64/native` |
| `osx-arm64` | Static (`.a`, native AOT only) | `static/osx-arm64` |
| `ios-arm64` | Static (`.a`, device only) | `runtimes/ios-arm64/native` |
| `iossimulator-arm64` | Static (`.a`, ARM64 simulator) | `runtimes/iossimulator-arm64/native` |
| `browser-wasm`, single-threaded | Static (`.a`) | `static/wasm-em3`, `static/wasm-em6` |
| `browser-wasm`, multi-threaded | Static (`.a`) | `static/wasm-mt-em3`, `static/wasm-mt-em6` |

The FFmpeg command-line programs, networking, device implementations, and general-purpose software video encoders are not included. macOS and iOS include VideoToolbox encoders; Windows includes Media Foundation encoders. Android includes H.264, HEVC, MPEG-4, VP8, VP9, and AV1 MediaCodec encoders, matching the enabled decoders where this FFmpeg backend provides an encoder (there is no MPEG-2 MediaCodec encoder). macOS and Windows also include libopus 1.6.1 for Opus encoding and the `hwdownload`, `hwupload`, `scale`, `format`, `aformat`, and `aresample` filters. Hardware scaling uses `scale_vt` on macOS and `scale_d3d11` on Windows.

The HLS and DASH demuxers and file protocol are enabled for applications that provide manifests, playlists, and segment resources through `AVFormatContext.io_open`. FFmpeg networking remains disabled; HTTP transport belongs to the consuming application.

## Photo formats

| Format | Demuxer | Decoder |
| --- | --- | --- |
| JPEG | `image2`, `jpeg_pipe` | `mjpeg` |
| PNG / APNG | `image2`, `png_pipe`, `apng` | `png`, `apng` |
| JPEG 2000 | `j2k_pipe` | `jpeg2000` |
| WebP (still and animated) | `image2`, `webp_pipe`, `webp_anim` | `webp` |
| TIFF | `image2`, `tiff_pipe` | `tiff` |
| AVIF | `mov` | `libdav1d` |
| HEIC | `mov` | `hevc` |
| JPEG XL (still and animated) | `jpegxl_pipe`, `jpegxl_anim` | `libjxl`, `libjxl_anim` |

JPEG XL is unavailable in the single-threaded browser-wasm variant, because libjxl's parallel runner needs pthreads.

Still JPEG XL encoding uses `libjxl` on all JPEG XL-enabled targets, including 8-bit SDR and 16-bit HDR inputs. Its dependencies and static archive inputs are already bundled; no additional codec library is required. Animated JPEG XL encoding is not enabled.

## Additional audio and video formats

Audio decoding includes WavPack (`wv`), AAC-LATM (`loas`), and the RealAudio
family in RealMedia (`rm`). RealVideo (`rv10`, `rv20`, `rv30`, `rv40`, `rv60`)
is also enabled. Video decoding includes FFV1, DNxHD, JPEG 2000, and VVC; MXF
and raw DNxHD, JPEG 2000, and VVC streams have matching demuxers.

## Subtitles

Common text and bitmap subtitle decoders (`ass`, `ssa`, `subrip`, `srt`,
`webvtt`, `movtext`, `text`, `ccaption`, `sami`, `microdvd`, `subviewer`,
`subviewer1`, `realtext`, `jacosub`, `mpl2`, `pjs`, `stl`, `vplayer`, `pgssub`,
`dvdsub`, `dvbsub`, and `xsub`), the `dvdsub` and `dvbsub` parsers, and
matching standalone subtitle demuxers (`sup`, `ass`, `srt`, `webvtt`, `vobsub`,
`lrc`, `microdvd`, `sami`, `subviewer`, `subviewer1`, `scc`, `realtext`,
`jacosub`, `mpl2`, `pjs`, `stl`, and `vplayer`) are enabled on every runtime.

## Shared libraries

Shared libraries are deployed automatically by the .NET SDK on Android, macOS, and Windows. Android sonames are unversioned (`libavcodec.so`), macOS dylibs use `@rpath` install names with an `@loader_path` rpath for sibling dependencies, and Windows DLLs use versioned names (`avcodec-63.dll`). FFmpeg's internal dependencies resolve from the application's native library directory. dav1d and libjxl are linked statically into the codec library and libxml2 into the format library, without adding runtime library dependencies. macOS and Windows also embed libopus in the codec library and ship its separate archive for static linking.

Generate managed declarations with LightStudio.NativeBindings using the package's exact-build headers and profiles. Shared deployment works with ordinary .NET applications and NativeAOT; leave `EnableStaticFfmpeg` unset or `false` and set `NativeBindingsStatic` to `false`.

## NativeBindings

Reference the [LightStudio.NativeBindings](../native-bindings/README.md) package separately, as its README describes, and enable bindings in the project generating the managed declarations. This package supplies the native libraries and profiles, not the binding generator or generated managed API.

For a Windows x64 shared build:

```xml
<PropertyGroup>
  <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <NativeBindingsEnabled>true</NativeBindingsEnabled>
  <NativeBindingsPackageDirectory>$(LightStudioFfmpegPackageRoot)</NativeBindingsPackageDirectory>
  <NativeBindingsProfile>win-x64-shared</NativeBindingsProfile>
  <NativeBindingsStatic>false</NativeBindingsStatic>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="LightStudio.Ffmpeg" Version="9.1.0" />
</ItemGroup>
```

Declare the headers needed by the application on a partial class:

```csharp
using System.Reflection;
using LightStudio.NativeBindings;

[Include("libavcodec/avcodec.h", Access = BindingFlags.Public)]
[Include("libavformat/avformat.h", Access = BindingFlags.Public)]
[Include("libavutil/avutil.h", Access = BindingFlags.Public)]
[Include("libavfilter/avfilter.h", Access = BindingFlags.Public)]
[Include("libswresample/swresample.h", Access = BindingFlags.Public)]
[Include("libswscale/swscale.h", Access = BindingFlags.Public)]
public static unsafe partial class Ffmpeg;
```

Call FFmpeg through the generated `Ffmpeg` declarations. Configure the provider in this project; the package does not configure bindings for unrelated native libraries.

The profile matching the runtime and linkage, and for browser builds the threading model and Emscripten version, is selected automatically; `NativeBindingsProfile` selects one explicitly. Windows uses `<rid>-shared` or `<rid>-static`; Android and Apple use their RID. Browser profiles are `wasm-st-em3`, `wasm-mt-em3`, `wasm-st-em6`, and `wasm-mt-em6`, matching the application's threading model and Emscripten generation. Set `NativeBindingsStatic` to `true` for static NativeAOT, iOS, and browser builds to generate `__Internal` imports. Binding generation and native linking are separate: configure the package's linking settings below as well. Platform SDK/system headers must come from the matching toolchain.

## Exact-build headers and profiles

Each native build installs its public FFmpeg headers, including generated
`libavutil/avconfig.h` and `ffversion.h`, under
`native-bindings/profiles/<profile>/include/`. Android profiles are
`android-arm64` and `android-x64`; browser profiles are `wasm-st-em3`,
`wasm-mt-em3`, `wasm-st-em6`, and `wasm-mt-em6`. Apple profiles use their RID.
Windows static and shared builds have separate `<rid>-static` and
`<rid>-shared` profiles. Profile names are manifest keys, not ABI inference rules.

`native-bindings/manifest.json` identifies the package version and explicitly
describes each available profile, its compiler-derived ABI and predefined
macros, external sysroot/SDK identity, configure snapshots, upstream revisions,
header hashes, library hashes, features, and static link dependencies.
`LightStudioFfmpegNativeBindingsManifest` exposes its location to MSBuild
consumers. Existing runtime and static asset paths are unchanged. Select one
exact profile; do not substitute host headers or combine headers across builds.
Platform SDK/system headers are not redistributed and must be supplied from
the matching SDK. FFmpeg's public headers do not require the private headers
of its bundled codec dependencies.

This is a versioned **prototype** manifest, not a complete production binding
SDK. Symbol indexes, recursive system-header dependency identities, and frontend
ABI conformance still require extraction/validation by the binding tool.
No bindings, parser binaries, automatic profile selection, or new linking
behavior are provided. Configure snapshots are provenance, not executable
consumer instructions. Native builds and packing require Python 3.9 or later;
applications consuming the package do not. Packing validates the recorded
asset hashes and rejects stale or unsafe profile inputs.

For a partial local package, stage only the desired builds in an isolated
artifact root using `FFMPEG_ARTIFACTS_DIR`, then run:

```sh
dotnet pack package/ffmpeg/LightStudio.Ffmpeg.csproj -c Release \
  -p:FFmpegArtifactsPath=/absolute/path/to/partial-artifacts \
  -p:PackageVersion=9.1.0-prototype -o artifacts/packages
```

Only profiles actually present in that root are included. Partial packages
are for local prototyping, not replacement release packages. Emscripten's
exact version is recorded, not inferred from the `em3`/`em6` directory suffix.

## iOS

Target `ios-arm64` for devices or `iossimulator-arm64` for the ARM64 simulator
with .NET for iOS. The SDK automatically links the `.a`
assets in `runtimes/<rid>/native/`; no package-specific linking targets,
manual archive references, or `EnableStaticFfmpeg` setting are needed. Use
LightStudio.NativeBindings with `NativeBindingsStatic=true` and the matching RID profile
to generate `__Internal` imports.

The build targets iOS 15 or later and includes the common decoding and demuxing
components, pthreads, and VideoToolbox. Hardware codec availability depends on the
device and OS. All third-party dependencies are static; the application must
link the system `c++` and `z` libraries and the `CoreMedia`, `CoreVideo`, and
`VideoToolbox` frameworks through its iOS linker settings. Intel simulator
archives are not included. Static linking carries the LGPL obligations below.

Build on macOS with full Xcode and the iPhoneOS/iPhoneSimulator SDK using
`bash scripts/build-ffmpeg-osx-arm64.sh ios-arm64` or
`bash scripts/build-ffmpeg-osx-arm64.sh iossimulator-arm64`. The existing script defaults
to macOS when no argument is supplied. Set `IPHONEOS_DEPLOYMENT_TARGET` to
override the iOS minimum consistently across FFmpeg and its dependencies for
both device and simulator builds. Their archives are built separately and are
not interchangeable, even though both use ARM64.

## WebAssembly

The package injects the matching archives as `NativeFileReference` items automatically. `WasmEnableThreads=true` selects `static/wasm-mt-em<major>`; otherwise `static/wasm-em<major>` is used. Target frameworks through .NET 10 select `em3` (Emscripten 3.1.69); .NET 11 and newer select `em6` (6.0.2). This is a best-effort compatibility rule, not a guarantee for every workload/toolchain version. Multi-threaded applications must serve the cross-origin isolation headers that browser pthreads require. zlib and libxml2 are included as static archives, so the consuming project does not need to provide them.

## Windows

Windows libraries use the MSVC ABI and static MSVC C/C++ runtime (`/MT`), built with clang-cl, the Windows SDK, and the MSVC librarian. Both architectures ship 7 FFmpeg DLLs for shared deployment and 19 COFF `.lib` archives for static NativeAOT linking. The DLLs embed dav1d, JPEG XL, LCMS2, Brotli, Highway, libxml2, libopus, zlib, and the MSVC runtime, so no separate third-party or MinGW runtime DLLs are needed. The static archives include these dependencies separately and are not DLL import libraries. Windows libraries target Windows 10 or later; the consuming .NET version may impose additional requirements.

The format selection matches macOS. D3D11VA decoding is enabled for H.264, HEVC, AV1, VP9, MPEG-2, VC-1, and WMV3. Media Foundation provides `aac_mf`, `ac3_mf`, `av1_mf`, `h264_mf`, `hevc_mf`, and `mp3_mf` encoders. Set the encoder option `hw_encoding=1` to require hardware encoding. Runtime availability depends on Windows components, the GPU/driver, and the codec profile; Media Foundation is an encoding API in this FFmpeg build, not a separate decoding backend.

Assembly optimizations and runtime CPU detection are enabled. x64 uses NASM and inline assembly, including runtime-dispatched AVX2 and AVX-512 paths; JPEG XL's AVX-512 variants are enabled too. ARM64 uses Clang's assembler for NEON and supported architecture extensions, including dot-product, I8MM, SVE, and SME. Runtime dispatch keeps newer instructions off unsupported CPUs. libjxl does not include a second copy of Skia's skcms.

## Static linking with native AOT

Set `EnableStaticFfmpeg` to link the static archives into the AOT binary instead of deploying the shared libraries:

```xml
<PropertyGroup>
  <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  <PublishAot>true</PublishAot>
  <EnableStaticFfmpeg>true</EnableStaticFfmpeg>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <NativeBindingsEnabled>true</NativeBindingsEnabled>
  <NativeBindingsPackageDirectory>$(LightStudioFfmpegPackageRoot)</NativeBindingsPackageDirectory>
  <NativeBindingsProfile>win-x64-static</NativeBindingsProfile>
  <NativeBindingsStatic>true</NativeBindingsStatic>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="LightStudio.Ffmpeg" Version="9.1.0" />
  <DirectPInvoke Include="__Internal" />
</ItemGroup>
```

Use `android-arm64`, `android-x64`, `win-x64`, `win-arm64`, or `osx-arm64`. Reference LightStudio.NativeBindings and declare the FFmpeg headers as above, selecting the matching static profile and setting `NativeBindingsStatic=true`. Call the generated declarations through `__Internal`; `DirectPInvoke` configures those imports as direct calls for NativeAOT.

The package adds the native archives and required system libraries: `mfuuid`, `ole32`, `strmiids`, `user32`, and `bcrypt` on Windows; `c++`, `z`, `CoreMedia`, `CoreVideo`, and `VideoToolbox` on macOS; the NDK's `c++_static`, `c++abi`, and `unwind` archives and the `z`, `android`, `mediandk`, `log`, `dl`, `m`, and `c` platform libraries on Android. This package's shared libraries are removed from static publish output. `EnableStaticFfmpeg` is ignored without `PublishAot` and on unsupported RIDs. `LightStudioFfmpegStaticLibraryDir` can override the archive directory for local builds; Android and Windows consumers fail early if any required archive is missing.

### Android requirements

Each Android RID includes seven FFmpeg archives plus dav1d, libjxl, libjxl_cms, libjxl_threads, LCMS2, Highway, three Brotli archives, and libxml2. zlib remains an Android system library; the C++ runtime comes from the consuming NDK. JNI and MediaCodec support are retained. MediaCodec video decoders give each frame its packet's properties and side data, and the HEVC and AV1 decoders also attach `AV_FRAME_DATA_DOVI_METADATA`, `AV_FRAME_DATA_DOVI_RPU_BUFFER`, and `AV_FRAME_DATA_DYNAMIC_HDR_PLUS` parsed from the bitstream, matching the native decoders. The codec is configured with the stream's color range, standard, and transfer, which it reports for a bitstream that leaves them out.

Publish with .NET for Android NativeAOT (`PublishAot=true`) on .NET 10 or .NET 11; this opt-in does not enable static linking for Mono or CoreCLR .NET for Android applications. Static linking needs an Android NDK, the one the Android SDK resolves or `AndroidNdkDirectory`. The package links the NDK's C++ runtime and unwinder archives and the platform libraries of API level `LightStudioFfmpegAndroidApiLevel`, which defaults to the major part of `SupportedOSPlatformVersion`, as `NativeLibrary` files. The .NET 11 Android SDK links NativeAOT libraries with its own `ld` invocation, which takes `NativeLibrary` files but no `NativeSystemLibrary` or `LinkerArg` items, and .NET 10 links against the API 21 platform libraries. If the NDK has no platform libraries for that API level, set `LightStudioFfmpegAndroidApiLevel` to the newest level it provides that is not above `SupportedOSPlatformVersion`.

Match the Android API and NDK to the binaries: the build script defaults to API 21, while the publishing workflow selects API 35 with NDK r28c. Set `SupportedOSPlatformVersion` to 35 for the released archives. They call libc functions of API 28 and 29 (`iconv`, `glob`, `getentropy`, and `android_get_device_api_level`), which the final link reports as undefined symbols below API 29. The final link requests 16 KB page alignment and localizes symbols from the FFmpeg archive set with `--exclude-libs`; static calls must use direct bindings, not runtime symbol lookup. Link FFmpeg archives normally, not with blanket `--whole-archive`, because upstream libraries share some internal helper objects.

The LCMS-backed libjxl build audits installed archives to reject skcms definitions and references, avoiding a second skcms implementation alongside Skia. This is not general isolation of every dependency: additional copies of LCMS2, Brotli, Highway, dav1d, libxml2, or zlib can still conflict. Export localization does not prevent duplicate definitions within a static link; share one compatible implementation or namespace each private copy. LCMS2's public `cms*` API remains unchanged, so applications co-linking Photos should share its compatible LCMS implementation rather than whole-archive linking both copies.

## Licensing

FFmpeg is licensed under the GNU Lesser General Public License, version 2.1 or later; dav1d under the BSD 2-Clause license; libjxl and libopus under the BSD 3-Clause license; highway under the Apache License 2.0; brotli, LCMS2, and libxml2 under the MIT license; and zlib under the zlib license. The upstream licensing files, including the Opus royalty-free patent license references, are included in the package under `licenses/`.

Windows builds explicitly disable GPL, nonfree, and version-3-only FFmpeg components. Static linking still carries LGPL obligations: distributors must provide the applicable notices and source, and a way to relink the application with a modified library, such as suitable application object files and build instructions. A NativeAOT executable or this NuGet package alone is not a complete relinking kit.
