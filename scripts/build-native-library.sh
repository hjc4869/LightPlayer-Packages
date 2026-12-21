#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
usage="Usage: build-native-library.sh <sdl3|opus|zstd> <android-arm64|android-x64|win-x64|win-arm64|osx-arm64|ios-arm64|iossimulator-arm64|browser-wasm|browser-wasm-mt>"
library="${1:?$usage}"
rid="${2:?$usage}"
python="${PYTHON:-python3}"
jobs="${JOBS:-$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)}"

case "$library" in
  sdl3) source_dir="$root/sdl"; cmake_source="$source_dir"; stem=SDL3; windows_static=SDL3-static.lib; pc=sdl3 ;;
  opus) source_dir="$root/opus"; cmake_source="$source_dir"; stem=opus; windows_static=opus.lib; pc=opus ;;
  zstd) source_dir="$root/zstd"; cmake_source="$source_dir/build/cmake"; stem=zstd; windows_static=zstd_static.lib; pc=libzstd ;;
  *) echo "$usage" >&2; exit 2 ;;
esac
if [[ ! -f "$cmake_source/CMakeLists.txt" ]]; then
  printf 'Initialize the %s submodule first: git submodule update --init -- %s\n' "${source_dir##*/}" "${source_dir##*/}" >&2
  exit 1
fi
for tool in cmake ninja "$python"; do
  command -v "$tool" >/dev/null 2>&1 || { printf "'%s' is required.\n" "$tool" >&2; exit 1; }
done

artifact_name="$library-$rid"
cmake_command=(cmake)
linkages=(shared static)
platform_args=()
c_flags=""
path() { printf '%s' "$1"; }

case "$rid" in
  android-arm64|android-x64)
    ndk="${ANDROID_NDK_HOME:-${ANDROID_NDK_ROOT:-}}"
    if [[ -z "$ndk" || ! -f "$ndk/build/cmake/android.toolchain.cmake" ]]; then
      echo "Set ANDROID_NDK_HOME to Android NDK r28c or newer." >&2
      exit 1
    fi
    api="${ANDROID_API_LEVEL:-21}"
    abi=arm64-v8a; triple=aarch64-linux-android
    [[ "$rid" != android-x64 ]] || { abi=x86_64; triple=x86_64-linux-android; }
    toolchain="$(echo "$ndk"/toolchains/llvm/prebuilt/*)"
    platform_args=("-DCMAKE_TOOLCHAIN_FILE=$ndk/build/cmake/android.toolchain.cmake"
      "-DANDROID_ABI=$abi" "-DANDROID_PLATFORM=android-$api" -DANDROID_STL=c++_static
      -DCMAKE_PLATFORM_NO_VERSIONED_SONAME=ON "-DCMAKE_SHARED_LINKER_FLAGS=-Wl,-z,max-page-size=16384")
    profile_compiler="\"$toolchain/bin/clang\" --target=$triple$api"
    profile_flags=""
    sysroot_kind=android-ndk
    sysroot_version="$(sed -n 's/^Pkg.Revision *= *//p' "$ndk/source.properties");api=$api"
    ;;
  win-x64|win-arm64)
    if [[ "${OS:-}" != Windows_NT ]]; then
      printf 'Build %s on Windows from Git Bash or MSYS2 in an MSVC developer environment.\n' "$rid" >&2
      exit 1
    fi
    arch=x64; triple=x86_64-pc-windows-msvc; processor=AMD64
    [[ "$rid" != win-arm64 ]] || { arch=arm64; triple=aarch64-pc-windows-msvc; processor=ARM64; }
    target_arch="${VSCMD_ARG_TGT_ARCH:-}"
    if [[ "${target_arch,,}" != "$arch" ]]; then
      printf 'Initialize the MSVC developer environment for the %s target before building %s.\n' "$arch" "$rid" >&2
      exit 1
    fi
    for tool in clang-cl clang llvm-readobj; do
      command -v "$tool" >/dev/null 2>&1 || { printf "LLVM's '%s' is required.\n" "$tool" >&2; exit 1; }
    done
    export MSYS2_ARG_CONV_EXCL='*'
    path() { cygpath -m "$1"; }
    # The MSVC ABI with the static CRT, as the FFmpeg and Photos Windows builds use.
    platform_args=(-DCMAKE_SYSTEM_NAME=Windows "-DCMAKE_SYSTEM_PROCESSOR=$processor"
      -DCMAKE_C_COMPILER=clang-cl -DCMAKE_CXX_COMPILER=clang-cl
      "-DCMAKE_C_COMPILER_TARGET=$triple" "-DCMAKE_CXX_COMPILER_TARGET=$triple"
      -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded)
    profile_compiler="clang --target=$triple"
    profile_flags="-fms-compatibility -fms-extensions -D_MT"
    sysroot_kind=windows-sdk
    sysroot_version="${WindowsSDKVersion:?Initialize the Windows SDK environment}"
    sysroot_version="${sysroot_version%\\};msvc=${VCToolsVersion:?Initialize the MSVC environment};crt=static"
    ;;
  osx-arm64|ios-arm64|iossimulator-arm64)
    if [[ "$(uname -s)" != Darwin ]]; then
      printf 'Build %s on macOS with Xcode installed.\n' "$rid" >&2
      exit 1
    fi
    case "$rid" in
      osx-arm64) sdk=macosx; deployment="${MACOSX_DEPLOYMENT_TARGET:-11.0}"; min_flag=-mmacosx-version-min ;;
      ios-arm64) sdk=iphoneos; deployment="${IPHONEOS_DEPLOYMENT_TARGET:-15.0}"; min_flag=-miphoneos-version-min ;;
      *) sdk=iphonesimulator; deployment="${IPHONEOS_DEPLOYMENT_TARGET:-15.0}"; min_flag=-mios-simulator-version-min ;;
    esac
    sdk_path="$(xcrun --sdk "$sdk" --show-sdk-path)"
    platform_args=(-DCMAKE_OSX_ARCHITECTURES=arm64 "-DCMAKE_OSX_SYSROOT=$sdk_path" "-DCMAKE_OSX_DEPLOYMENT_TARGET=$deployment")
    if [[ "$rid" == osx-arm64 ]]; then
      platform_args+=(-DCMAKE_INSTALL_NAME_DIR=@rpath -DCMAKE_PLATFORM_NO_VERSIONED_SONAME=ON)
    else
      platform_args+=(-DCMAKE_SYSTEM_NAME=iOS)
      linkages=(static)
    fi
    profile_compiler="\"$(xcrun --sdk "$sdk" --find clang)\""
    profile_flags="-arch arm64 $min_flag=$deployment -isysroot \"$sdk_path\""
    sysroot_kind="$sdk"
    sysroot_version="$(xcrun --sdk "$sdk" --show-sdk-version);deployment=$deployment"
    ;;
  browser-wasm|browser-wasm-mt)
    command -v emcc >/dev/null 2>&1 || { echo "Activate the Emscripten SDK first." >&2; exit 1; }
    emsdk_version="$(emcc -dumpversion)"
    case "$emsdk_version" in
      3.*|6.*) artifact_name+="-em${emsdk_version%%.*}" ;;
      *) printf 'Unsupported Emscripten version: %s. Use SDK 3.x or 6.x.\n' "$emsdk_version" >&2; exit 1 ;;
    esac
    cmake_command=(emcmake cmake)
    linkages=(static)
    c_flags="-msimd128"
    [[ "$rid" != browser-wasm-mt ]] || c_flags+=" -pthread"
    profile_compiler=emcc
    profile_flags="$c_flags"
    sysroot_kind=emscripten
    sysroot_version="$emsdk_version"
    ;;
  *)
    printf 'Unsupported RID: %s\n%s\n' "$rid" "$usage" >&2
    exit 2
    ;;
esac

library_args=()
shared_args=()
static_args=()
case "$library" in
  sdl3)
    library_args=(-DSDL_TESTS=OFF -DSDL_TEST_LIBRARY=OFF -DSDL_EXAMPLES=OFF -DSDL_INSTALL_DOCS=OFF
      -DSDL_INSTALL_CPACK=OFF -DSDL_VENDOR_INFO=LightStudio)
    shared_args=(-DSDL_SHARED=ON -DSDL_STATIC=OFF)
    static_args=(-DSDL_SHARED=OFF -DSDL_STATIC=ON -DSDL_ANDROID_JAR=OFF)
    if [[ "$rid" == android-* ]]; then
      android_sdk="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
      if [[ -z "$android_sdk" ]] || ! command -v javac >/dev/null 2>&1; then
        echo "SDL's Android Java classes need javac and ANDROID_HOME with an installed platforms;android-* package." >&2
        exit 1
      fi
      shared_args+=(-DSDL_ANDROID_JAR=ON "-DSDL_ANDROID_HOME=$android_sdk")
      # Java 8 class files for every D8 version; SDL's CMake sets its own javac flags.
      export JDK_JAVAC_OPTIONS="--release 8"
    fi
    [[ "$rid" != browser-wasm-mt ]] || library_args+=(-DSDL_PTHREADS=ON)
    ;;
  opus)
    # Opus takes its version from the release tag; without it the library reports version 0.
    version="$(git -C "$(path "$source_dir")" describe --tags --exact-match --match 'v*' 2>/dev/null)" || {
      echo "The opus submodule commit has no release tag. Fetch its tags: git -C opus fetch --tags" >&2
      exit 1
    }
    library_args=(-DOPUS_BUILD_TESTING=OFF -DOPUS_BUILD_PROGRAMS=OFF -DOPUS_INSTALL_PKG_CONFIG_MODULE=ON)
    shared_args=(-DBUILD_SHARED_LIBS=ON -DOPUS_BUILD_SHARED_LIBRARY=ON)
    static_args=(-DBUILD_SHARED_LIBS=OFF -DOPUS_BUILD_SHARED_LIBRARY=OFF)
    case "$rid" in
      # AArch64 always has NEON; Opus cannot detect it at run time on every target.
      *-arm64) library_args+=(-DOPUS_MAY_HAVE_NEON=OFF -DOPUS_PRESUME_NEON=ON)
        c_flags+=" -DOPUS_ARM_MAY_HAVE_NEON -DOPUS_ARM_MAY_HAVE_NEON_INTR" ;;
      # Not every Emscripten link of the .NET SDK provides the stack protector's runtime symbols.
      browser-wasm*) library_args+=(-DOPUS_DISABLE_INTRINSICS=ON -DOPUS_STACK_PROTECTOR=OFF -DOPUS_FORTIFY_SOURCE=OFF) ;;
    esac
    [[ "$rid" != win-* ]] || library_args+=(-DOPUS_STATIC_RUNTIME=ON)
    ;;
  zstd)
    threads=ON
    [[ "$rid" != browser-wasm ]] || threads=OFF
    library_args=(-DZSTD_BUILD_PROGRAMS=OFF -DZSTD_BUILD_TESTS=OFF -DZSTD_BUILD_CONTRIB=OFF
      -DZSTD_LEGACY_SUPPORT=OFF "-DZSTD_MULTITHREAD_SUPPORT=$threads")
    shared_args=(-DZSTD_BUILD_SHARED=ON -DZSTD_BUILD_STATIC=OFF)
    [[ "$rid" == win-* ]] || shared_args+=(-DCMAKE_C_VISIBILITY_PRESET=hidden)
    static_args=(-DZSTD_BUILD_SHARED=OFF -DZSTD_BUILD_STATIC=ON)
    [[ "$rid" != win-* ]] || library_args+=(-DZSTD_USE_STATIC_RUNTIME=ON)
    ;;
esac

build_root="${NATIVE_LIBRARY_BUILD_DIR:-$root/artifacts/build/$artifact_name}"
artifact="${NATIVE_LIBRARY_ARTIFACTS_DIR:-$root/artifacts}/$artifact_name"
rm -rf -- "$build_root" "$artifact"
mkdir -p "$build_root" "$artifact"

options_file="$build_root/cmake-options.txt"
: >"$options_file"
for linkage in "${linkages[@]}"; do
  build_dir="$build_root/$linkage"
  prefix="$build_root/$linkage-install"
  args=(-G Ninja -DCMAKE_BUILD_TYPE=Release "-DCMAKE_INSTALL_PREFIX=$(path "$prefix")"
    -DCMAKE_INSTALL_LIBDIR=lib -DCMAKE_INSTALL_BINDIR=bin -DCMAKE_INSTALL_INCLUDEDIR=include
    -DCMAKE_POSITION_INDEPENDENT_CODE=ON "${platform_args[@]}" "${library_args[@]}")
  [[ -z "$c_flags" ]] || args+=("-DCMAKE_C_FLAGS=${c_flags# }" "-DCMAKE_CXX_FLAGS=${c_flags# }")
  if [[ "$linkage" == shared ]]; then args+=("${shared_args[@]}"); else args+=("${static_args[@]}"); fi
  { printf '%s:' "$linkage"; printf ' %q' "${args[@]}"; printf '\n'; } >>"$options_file"
  "${cmake_command[@]}" -S "$(path "$cmake_source")" -B "$(path "$build_dir")" "${args[@]}"
  cmake --build "$(path "$build_dir")" --parallel "$jobs"
  cmake --install "$(path "$build_dir")"
done

static_prefix="$build_root/static-install"
if [[ "$rid" == win-* ]]; then
  cp "$static_prefix/lib/$windows_static" "$artifact/$stem.lib"
else
  cp "$static_prefix/lib/lib$stem.a" "$artifact/"
  # The NDK toolchain compiles with -g; consumers link the archives into stripped libraries.
  [[ "$rid" != android-* ]] || "$toolchain/bin/llvm-strip" --strip-debug "$artifact/lib$stem.a"
fi
if [[ " ${linkages[*]} " == *" shared "* ]]; then
  shared_prefix="$build_root/shared-install"
  diff -r "$shared_prefix/include" "$static_prefix/include"
  case "$rid" in
    win-*) cp "$shared_prefix/bin/$stem.dll" "$artifact/" ;;
    osx-*) cp -L "$shared_prefix/lib/lib$stem.dylib" "$artifact/"; codesign --force --sign - "$artifact/lib$stem.dylib" ;;
    android-*) cp -L "$shared_prefix/lib/lib$stem.so" "$artifact/"; "$toolchain/bin/llvm-strip" --strip-unneeded "$artifact/lib$stem.so" ;;
  esac
fi
if [[ "$library" == sdl3 && "$rid" == android-* ]]; then
  java_dir="$shared_prefix/share/java/SDL3"
  cp "$java_dir/SDL3-$(sed -n 's/^Version: //p' "$static_prefix/lib/pkgconfig/sdl3.pc").jar" "$artifact/SDL3.jar"
  cp "$java_dir/proguard.txt" "$artifact/SDL3.proguard.txt"
fi
if [[ "$library" == opus ]] && ! grep -qx "Version: ${version#v}" "$static_prefix/lib/pkgconfig/opus.pc"; then
  printf 'Opus did not configure release version %s.\n' "${version#v}" >&2
  exit 1
fi

if [[ "$rid" == android-* ]]; then
  mkdir -p "$artifact/licenses/toolchain"
  cp "$toolchain/NOTICE" "$artifact/licenses/toolchain/NOTICE.toolchain"
fi
configuration=("$(path "$static_prefix/lib/pkgconfig/$pc.pc")" "$(path "$options_file")")
if [[ "$library" == sdl3 ]]; then
  configuration+=("$(path "$build_root/static/include-config-release/build_config/SDL_build_config.h")")
fi
profile="${artifact_name#"$library-"}"
"$python" "$(path "$root/scripts/native-library-bindings.py")" stage "$library" "$(path "$artifact")" "$rid" "$profile" \
  --include "$(path "$static_prefix/include")" --compiler "$profile_compiler" --flags="$profile_flags" \
  --sysroot-kind "$sysroot_kind" --sysroot-version "$sysroot_version" --configuration "${configuration[@]}"

printf 'Built %s %s (%s) in %s\n' "$library" "$rid" "${linkages[*]}" "$artifact"
