#!/usr/bin/env bash

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version=20261202
archive_name="llvm-mingw-$version-ucrt-ubuntu-22.04-x86_64"
toolchains="$repo_root/artifacts/toolchains"
archive="$toolchains/$archive_name.tar.xz"
checksum=a6e2251b0e80035795726afe6b8f5be7c095826ff28434188ce18c4b82f0802b

if [[ "$(uname -sm)" != 'Linux x86_64' ]]; then
  echo 'The pinned LLVM-MinGW toolchain requires x86_64 Linux (Ubuntu 22.04 or compatible).' >&2
  exit 1
fi

mkdir -p "$toolchains"
if [[ ! -f "$archive" ]]; then
  curl --fail --location --retry 3 \
    "https://github.com/mstorsjo/llvm-mingw/releases/download/$version/$archive_name.tar.xz" \
    --output "$archive"
fi
printf '%s  %s\n' "$checksum" "$archive" | sha256sum --check
if [[ ! -x "$toolchains/$archive_name/bin/aarch64-w64-mingw32-clang" ]]; then
  tar -xJf "$archive" -C "$toolchains"
fi
"$toolchains/$archive_name/bin/aarch64-w64-mingw32-clang" --version
printf 'LLVM-MinGW installed at %s\n' "$toolchains/$archive_name"