#!/usr/bin/env bash

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ffmpeg_dir="$repo_root/ffmpeg"
artifact_name="ffmpeg-android"
build_root="${FFMPEG_BUILD_DIR:-$repo_root/artifacts/build/$artifact_name}"
artifacts_root="${FFMPEG_ARTIFACTS_DIR:-$repo_root/artifacts/$artifact_name}"
android_api="${ANDROID_API_LEVEL:-21}"
android_ndk_home="${ANDROID_NDK_HOME:-${ANDROID_NDK_LATEST_HOME:-${ANDROID_NDK_ROOT:-}}}"

if [[ ! -x "$ffmpeg_dir/configure" ]]; then
  echo "FFmpeg is not initialized at '$ffmpeg_dir'. Run 'git submodule update --init'." >&2
  exit 1
fi

# MediaCodec returns no dynamic HDR metadata; the patch parses it from the decoder's input packets.
ffmpeg_patch="$repo_root/patches/ffmpeg-mediacodec-hdr-metadata.patch"
if ! git -C "$ffmpeg_dir" apply --reverse --check "$ffmpeg_patch" 2>/dev/null; then
  git -C "$ffmpeg_dir" apply --check "$ffmpeg_patch"
  git -C "$ffmpeg_dir" apply "$ffmpeg_patch"
fi

if [[ -z "$android_ndk_home" || ! -d "$android_ndk_home" ]]; then
  echo "Android NDK not found. Set ANDROID_NDK_HOME to a valid NDK installation." >&2
  exit 1
fi

shopt -s nullglob
prebuilt_dirs=("$android_ndk_home"/toolchains/llvm/prebuilt/*/)
shopt -u nullglob

if [[ ${#prebuilt_dirs[@]} -eq 0 ]]; then
  echo "No LLVM toolchain was found under '$android_ndk_home/toolchains/llvm/prebuilt'." >&2
  exit 1
fi

toolchain="${prebuilt_dirs[0]%/}"
toolchain_bin="$toolchain/bin"
sysroot="$toolchain/sysroot"
ar="$toolchain_bin/llvm-ar"
ranlib="$toolchain_bin/llvm-ranlib"
nm="$toolchain_bin/llvm-nm"
strip="$toolchain_bin/llvm-strip"

for tool in "$ar" "$ranlib" "$nm" "$strip"; do
  if [[ ! -x "$tool" ]]; then
    echo "Expected the NDK to provide '$tool'." >&2
    exit 1
  fi
done

library_names=(libavdevice libavfilter libavcodec libavformat libavutil libswresample libswscale)

if [[ -f "$ffmpeg_dir/ffbuild/config.mak" ]]; then
  make -C "$ffmpeg_dir" distclean
fi

rm -rf -- "$artifacts_root"

build_abi() {
  local abi="$1"
  local ffmpeg_arch triple dotnet_rid
  case "$abi" in
    arm64)
      ffmpeg_arch=aarch64
      triple=aarch64-linux-android
      dotnet_rid=android-arm64
      ;;
    x64)
      ffmpeg_arch=x86_64
      triple=x86_64-linux-android
      dotnet_rid=android-x64
      ;;
    *)
      echo "Unknown Android ABI '$abi'. Expected 'arm64' or 'x64'." >&2
      exit 2
      ;;
  esac

  local cc="$toolchain_bin/${triple}${android_api}-clang"
  local cxx="$toolchain_bin/${triple}${android_api}-clang++"

  if [[ ! -x "$cc" || ! -x "$cxx" ]]; then
    echo "Expected the NDK to provide the '$triple' compilers for API $android_api." >&2
    exit 1
  fi

  local build_dir="$build_root/$dotnet_rid"
  local artifacts_dir="$artifacts_root/$dotnet_rid"
  local dav1d_prefix="$build_dir/dav1d"
  local libjxl_prefix="$build_dir/libjxl"
  local libxml2_prefix="$build_dir/libxml2"

  rm -rf -- "$build_dir"
  mkdir -p "$build_dir"

  ANDROID_API_LEVEL="$android_api" "$repo_root/scripts/build-dav1d.sh" \
    "$dotnet_rid" "$dav1d_prefix" "$build_dir/dav1d-build"

  ANDROID_API_LEVEL="$android_api" "$repo_root/scripts/build-libjxl.sh" \
    "$dotnet_rid" "$libjxl_prefix" "$build_dir/libjxl-build"

  ANDROID_API_LEVEL="$android_api" "$repo_root/scripts/build-libxml2.sh" \
    "$dotnet_rid" "$libxml2_prefix" "$build_dir/libxml2-build"

  # Keep pkg-config away from the host libraries while cross-compiling.
  export PKG_CONFIG_LIBDIR="$dav1d_prefix/lib/pkgconfig:$libjxl_prefix/lib/pkgconfig:$libxml2_prefix/lib/pkgconfig"
  export PKG_CONFIG_PATH="$PKG_CONFIG_LIBDIR"

  pushd "$build_dir" >/dev/null

  "$ffmpeg_dir/configure" \
    --cc="$cc" \
    --cxx="$cxx" \
    --ar="$ar" \
    --ranlib="$ranlib" \
    --nm="$nm" \
    --strip="$strip" \
    --target-os=android \
    --arch="$ffmpeg_arch" \
    --enable-cross-compile \
    --sysroot="$sysroot" \
    --enable-static \
    --enable-shared \
    --enable-pic \
    --enable-pthreads \
    --disable-w32threads \
    --disable-os2threads \
    --disable-programs \
    --disable-debug \
    --disable-doc \
    --enable-swscale \
    --enable-avfilter \
    --enable-avdevice \
    --disable-filters \
    --disable-devices \
    --disable-network \
    --disable-autodetect \
    --enable-jni \
    --enable-mediacodec \
    --disable-vaapi \
    --disable-vdpau \
    --disable-d3d11va \
    --disable-dxva2 \
    --disable-runtime-cpudetect \
    --disable-protocols \
    --enable-protocol=file \
    --disable-bsfs \
    --disable-muxers \
    --disable-demuxers \
    --disable-parsers \
    --disable-decoders \
    --disable-encoders \
    --pkg-config-flags=--static \
    --enable-zlib \
    --enable-libxml2 \
    --enable-libdav1d \
    --enable-decoder=libdav1d \
    --enable-libjxl \
    --enable-decoder=libjxl \
    --enable-decoder=libjxl_anim \
    --enable-encoder=libjxl \
    --enable-parser=aac \
    --enable-parser=aac_latm \
    --enable-parser=flac \
    --enable-parser=mpegaudio \
    --enable-parser=tak \
    --enable-parser=vorbis \
    --enable-parser=h264 \
    --enable-parser=hevc \
    --enable-parser=mpeg4video \
    --enable-parser=mpegvideo \
    --enable-parser=vp8 \
    --enable-parser=vp9 \
    --enable-parser=av1 \
    --enable-parser=vvc \
    --enable-parser=vc1 \
    --enable-parser=rv34 \
    --enable-parser=mjpeg \
    --enable-parser=h263 \
    --enable-parser=ac3 \
    --enable-parser=dca \
    --enable-parser=opus \
    --enable-parser=mlp \
    --enable-parser=png \
    --enable-parser=webp \
    --enable-parser=jpegxl \
    --enable-parser=dvbsub \
    --enable-parser=dvdsub \
    --enable-demuxer=aac \
    --enable-demuxer=loas \
    --enable-demuxer=ape \
    --enable-demuxer=asf \
    --enable-demuxer=dash \
    --enable-demuxer=hls \
    --enable-demuxer=mov \
    --enable-demuxer=mxf \
    --enable-demuxer=rm \
    --enable-demuxer=matroska \
    --enable-demuxer=mpegts \
    --enable-demuxer=mpegps \
    --enable-demuxer=flv \
    --enable-demuxer=avi \
    --enable-demuxer=h264 \
    --enable-demuxer=hevc \
    --enable-demuxer=vvc \
    --enable-demuxer=dnxhd \
    --enable-demuxer=m4v \
    --enable-demuxer=mpegvideo \
    --enable-demuxer=rawvideo \
    --enable-demuxer=ogg \
    --enable-demuxer=flac \
    --enable-demuxer=tak \
    --enable-demuxer=tta \
    --enable-demuxer=wav \
    --enable-demuxer=wv \
    --enable-demuxer=xwma \
    --enable-demuxer=mp3 \
    --enable-demuxer=pcm_alaw \
    --enable-demuxer=pcm_f32be \
    --enable-demuxer=pcm_f32le \
    --enable-demuxer=pcm_f64be \
    --enable-demuxer=pcm_f64le \
    --enable-demuxer=pcm_mulaw \
    --enable-demuxer=pcm_s16be \
    --enable-demuxer=pcm_s16le \
    --enable-demuxer=pcm_s24be \
    --enable-demuxer=pcm_s24le \
    --enable-demuxer=pcm_s32be \
    --enable-demuxer=pcm_s32le \
    --enable-demuxer=pcm_s8 \
    --enable-demuxer=pcm_u16be \
    --enable-demuxer=pcm_u16le \
    --enable-demuxer=pcm_u24be \
    --enable-demuxer=pcm_u24le \
    --enable-demuxer=pcm_u32be \
    --enable-demuxer=pcm_u32le \
    --enable-demuxer=pcm_u8 \
    --enable-demuxer=image2 \
    --enable-demuxer=image2pipe \
    --enable-demuxer=image_j2k_pipe \
    --enable-demuxer=image_jpeg_pipe \
    --enable-demuxer=image_png_pipe \
    --enable-demuxer=image_webp_pipe \
    --enable-demuxer=image_tiff_pipe \
    --enable-demuxer=image_jpegxl_pipe \
    --enable-demuxer=jpegxl_anim \
    --enable-demuxer=webp_anim \
    --enable-demuxer=apng \
    --enable-demuxer=sup \
    --enable-demuxer=ass \
    --enable-demuxer=srt \
    --enable-demuxer=webvtt \
    --enable-demuxer=vobsub \
    --enable-demuxer=lrc \
    --enable-demuxer=microdvd \
    --enable-demuxer=sami \
    --enable-demuxer=subviewer \
    --enable-demuxer=subviewer1 \
    --enable-demuxer=scc \
    --enable-demuxer=realtext \
    --enable-demuxer=jacosub \
    --enable-demuxer=mpl2 \
    --enable-demuxer=pjs \
    --enable-demuxer=stl \
    --enable-demuxer=vplayer \
    --enable-decoder=pgssub \
    --enable-decoder=dvdsub \
    --enable-decoder=dvbsub \
    --enable-decoder=xsub \
    --enable-decoder=ass \
    --enable-decoder=ssa \
    --enable-decoder=subrip \
    --enable-decoder=srt \
    --enable-decoder=webvtt \
    --enable-decoder=movtext \
    --enable-decoder=text \
    --enable-decoder=ccaption \
    --enable-decoder=sami \
    --enable-decoder=microdvd \
    --enable-decoder=subviewer \
    --enable-decoder=subviewer1 \
    --enable-decoder=realtext \
    --enable-decoder=jacosub \
    --enable-decoder=mpl2 \
    --enable-decoder=pjs \
    --enable-decoder=stl \
    --enable-decoder=vplayer \
    --enable-decoder=aac \
    --enable-decoder=aac_latm \
    --enable-decoder=alac \
    --enable-decoder=ape \
    --enable-decoder=atrac3 \
    --enable-decoder=cook \
    --enable-decoder=flac \
    --enable-decoder=mp3float \
    --enable-decoder=ra_144 \
    --enable-decoder=ra_288 \
    --enable-decoder=ralf \
    --enable-decoder=sipr \
    --enable-decoder=tak \
    --enable-decoder=tta \
    --enable-decoder=vorbis \
    --enable-decoder=wavpack \
    --enable-decoder=wmalossless \
    --enable-decoder=wmapro \
    --enable-decoder=wmav1 \
    --enable-decoder=wmav2 \
    --enable-decoder=h264 \
    --enable-decoder=hevc \
    --enable-decoder=rawvideo \
    --enable-decoder=dnxhd \
    --enable-decoder=ffv1 \
    --enable-decoder=jpeg2000 \
    --enable-decoder=mpeg1video \
    --enable-decoder=mpeg2video \
    --enable-decoder=mpeg4 \
    --enable-decoder=msmpeg4v1 \
    --enable-decoder=msmpeg4v2 \
    --enable-decoder=msmpeg4v3 \
    --enable-decoder=vc1 \
    --enable-decoder=wmv1 \
    --enable-decoder=wmv2 \
    --enable-decoder=wmv3 \
    --enable-decoder=rv10 \
    --enable-decoder=rv20 \
    --enable-decoder=rv30 \
    --enable-decoder=rv40 \
    --enable-decoder=rv60 \
    --enable-decoder=vp8 \
    --enable-decoder=vp9 \
    --enable-decoder=av1 \
    --enable-decoder=vvc \
    --enable-decoder=theora \
    --enable-decoder=flv \
    --enable-decoder=h263 \
    --enable-decoder=mjpeg \
    --enable-decoder=prores \
    --enable-decoder=ac3 \
    --enable-decoder=eac3 \
    --enable-decoder=dca \
    --enable-decoder=opus \
    --enable-decoder=mp1float \
    --enable-decoder=mp2float \
    --enable-decoder=truehd \
    --enable-decoder=pcm_alaw \
    --enable-decoder=pcm_bluray \
    --enable-decoder=pcm_dvd \
    --enable-decoder=pcm_f16le \
    --enable-decoder=pcm_f24le \
    --enable-decoder=pcm_f32be \
    --enable-decoder=pcm_f32le \
    --enable-decoder=pcm_f64be \
    --enable-decoder=pcm_f64le \
    --enable-decoder=pcm_lxf \
    --enable-decoder=pcm_mulaw \
    --enable-decoder=pcm_s16be \
    --enable-decoder=pcm_s16be_planar \
    --enable-decoder=pcm_s16le \
    --enable-decoder=pcm_s16le_planar \
    --enable-decoder=pcm_s24be \
    --enable-decoder=pcm_s24daud \
    --enable-decoder=pcm_s24le \
    --enable-decoder=pcm_s24le_planar \
    --enable-decoder=pcm_s32be \
    --enable-decoder=pcm_s32le \
    --enable-decoder=pcm_s32le_planar \
    --enable-decoder=pcm_s64be \
    --enable-decoder=pcm_s64le \
    --enable-decoder=pcm_s8 \
    --enable-decoder=pcm_s8_planar \
    --enable-decoder=pcm_sga \
    --enable-decoder=pcm_u16be \
    --enable-decoder=pcm_u16le \
    --enable-decoder=pcm_u24be \
    --enable-decoder=pcm_u24le \
    --enable-decoder=pcm_u32be \
    --enable-decoder=pcm_u32le \
    --enable-decoder=pcm_u8 \
    --enable-decoder=pcm_vidc \
    --enable-decoder=png \
    --enable-decoder=apng \
    --enable-decoder=webp \
    --enable-decoder=tiff \
    --enable-decoder=h264_mediacodec \
    --enable-decoder=hevc_mediacodec \
    --enable-decoder=mpeg4_mediacodec \
    --enable-decoder=mpeg2_mediacodec \
    --enable-decoder=vp8_mediacodec \
    --enable-decoder=vp9_mediacodec \
    --enable-decoder=av1_mediacodec \
    --enable-encoder=h264_mediacodec \
    --enable-encoder=hevc_mediacodec \
    --enable-encoder=mpeg4_mediacodec \
    --enable-encoder=vp8_mediacodec \
    --enable-encoder=vp9_mediacodec \
    --enable-encoder=av1_mediacodec \
    --enable-stripping

  if ! grep -q '^#define HAVE_PTHREADS 1$' config.h; then
    echo "FFmpeg did not configure pthread support for Android $dotnet_rid." >&2
    exit 1
  fi

  if ! grep -q '^#define CONFIG_LIBDAV1D_DECODER 1$' config_components.h; then
    echo "FFmpeg did not enable the libdav1d decoder for Android $dotnet_rid." >&2
    exit 1
  fi

  if ! grep -q '^#define CONFIG_LIBJXL_DECODER 1$' config_components.h; then
    echo "FFmpeg did not enable the libjxl decoder for Android $dotnet_rid." >&2
    exit 1
  fi

  for component in RAWVIDEO_DECODER RAWVIDEO_DEMUXER AAC_LATM_DECODER WAVPACK_DECODER \
    FFV1_DECODER DNXHD_DECODER JPEG2000_DECODER RA_144_DECODER RA_288_DECODER \
    RALF_DECODER COOK_DECODER ATRAC3_DECODER SIPR_DECODER RV10_DECODER RV20_DECODER \
    RV30_DECODER RV40_DECODER RV60_DECODER VVC_DECODER WV_DEMUXER LOAS_DEMUXER \
    DNXHD_DEMUXER MXF_DEMUXER IMAGE_J2K_PIPE_DEMUXER RM_DEMUXER VVC_DEMUXER \
    RV34_PARSER VVC_PARSER LIBJXL_ENCODER H264_MEDIACODEC_ENCODER HEVC_MEDIACODEC_ENCODER \
    MPEG4_MEDIACODEC_ENCODER VP8_MEDIACODEC_ENCODER VP9_MEDIACODEC_ENCODER AV1_MEDIACODEC_ENCODER; do
    if ! grep -q "^#define CONFIG_${component} 1$" config_components.h; then
      echo "FFmpeg did not enable $component for Android $dotnet_rid." >&2
      exit 1
    fi
  done

  if ! grep -q '^#define CONFIG_ZLIB 1$' config.h; then
    echo "FFmpeg did not enable zlib for Android $dotnet_rid; the PNG decoder needs it." >&2
    exit 1
  fi

  if ! grep -q '^#define CONFIG_LIBXML2 1$' config.h; then
    echo "FFmpeg did not enable libxml2 for DASH on Android $dotnet_rid." >&2
    exit 1
  fi

  if ! grep -q '^#define CONFIG_NETWORK 0$' config.h; then
    echo "FFmpeg unexpectedly enabled networking for Android $dotnet_rid." >&2
    exit 1
  fi

  local protocol
  for protocol in HTTP HTTPS TCP TLS; do
    if ! grep -q "^#define CONFIG_${protocol}_PROTOCOL 0$" config_components.h; then
      echo "FFmpeg unexpectedly enabled the $protocol protocol for Android $dotnet_rid." >&2
      exit 1
    fi
  done

  local component
  for component in DASH_DEMUXER HLS_DEMUXER FILE_PROTOCOL \
    SUP_DEMUXER ASS_DEMUXER SRT_DEMUXER WEBVTT_DEMUXER VOBSUB_DEMUXER LRC_DEMUXER \
    MICRODVD_DEMUXER SAMI_DEMUXER SUBVIEWER_DEMUXER SUBVIEWER1_DEMUXER SCC_DEMUXER \
    REALTEXT_DEMUXER JACOSUB_DEMUXER MPL2_DEMUXER PJS_DEMUXER STL_DEMUXER VPLAYER_DEMUXER \
    PGSSUB_DECODER DVDSUB_DECODER DVBSUB_DECODER XSUB_DECODER ASS_DECODER SSA_DECODER \
    SUBRIP_DECODER SRT_DECODER WEBVTT_DECODER MOVTEXT_DECODER TEXT_DECODER CCAPTION_DECODER \
    SAMI_DECODER MICRODVD_DECODER SUBVIEWER_DECODER SUBVIEWER1_DECODER REALTEXT_DECODER \
    JACOSUB_DECODER MPL2_DECODER PJS_DECODER STL_DECODER VPLAYER_DECODER \
    DVBSUB_PARSER DVDSUB_PARSER \
    PNG_DECODER WEBP_DECODER TIFF_DECODER MJPEG_DECODER \
    IMAGE_PNG_PIPE_DEMUXER IMAGE_JPEG_PIPE_DEMUXER IMAGE_WEBP_PIPE_DEMUXER \
    IMAGE_TIFF_PIPE_DEMUXER IMAGE_JPEGXL_PIPE_DEMUXER; do
    if ! grep -q "^#define CONFIG_$component 1$" config_components.h; then
      echo "FFmpeg did not enable $component for Android $dotnet_rid." >&2
      exit 1
    fi
  done

  local build_jobs="${FFMPEG_BUILD_JOBS:-$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)}"
  make -j"$build_jobs"

  mkdir -p "$artifacts_dir"

  local library_name
  local static_targets=()
  for library_name in "${library_names[@]}"; do
    cp -L "$build_dir/$library_name/$library_name.so" "$artifacts_dir/$library_name.so"
    static_targets+=("$library_name/$library_name.a")
  done

  rm -f -- "${static_targets[@]}"
  make -j"$build_jobs" CONFIG_SHARED= "${static_targets[@]}"
  for library_name in "${library_names[@]}"; do
    cp "$build_dir/$library_name/$library_name.a" "$artifacts_dir/$library_name.a"
  done

  local archives=(
    "$dav1d_prefix/lib/libdav1d.a"
    "$libjxl_prefix/lib/libjxl.a"
    "$libjxl_prefix/lib/libjxl_cms.a"
    "$libjxl_prefix/lib/libjxl_threads.a"
    "$libjxl_prefix/lib/liblcms2.a"
    "$libjxl_prefix/lib/libhwy.a"
    "$libjxl_prefix/lib/libbrotlicommon.a"
    "$libjxl_prefix/lib/libbrotlidec.a"
    "$libjxl_prefix/lib/libbrotlienc.a"
    "$libxml2_prefix/lib/libxml2.a"
  )
  local archive
  for archive in "${archives[@]}"; do
    cp "$archive" "$artifacts_dir/"
  done

  make install-headers prefix="$artifacts_dir/native-bindings/profiles/$dotnet_rid"
  python3 "$repo_root/scripts/ffmpeg-native-bindings.py" stage \
    "$artifacts_dir" "$build_dir" "$dotnet_rid" "$dotnet_rid" \
    --compiler "$cc" --sysroot "$sysroot" --sysroot-kind android-ndk \
    --sysroot-version "$(sed -n 's/^Pkg.Revision *= *//p' "$android_ndk_home/source.properties");api=$android_api"

  popd >/dev/null

  printf "Staged %d FFmpeg shared libraries and %d static archives for '%s' in %s\n" \
    "${#library_names[@]}" "$((${#library_names[@]} + ${#archives[@]}))" "$dotnet_rid" "$artifacts_dir"
}

for abi in arm64 x64; do
  build_abi "$abi"
done

printf "Completed Android FFmpeg build for android-arm64 and android-x64 in %s\n" "$artifacts_root"
