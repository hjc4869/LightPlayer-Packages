#!/usr/bin/env python3
import argparse
import importlib.util
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import zipfile


def load(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), Path(__file__).with_name(f"{name}.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


# The SkiaSharp checkout, its pinned revision and the Skia source fixes are shared with AvaloniaStatic.
skia_build = load("build-avalonia-static")
ROOT, SOURCES, run = skia_build.ROOT, skia_build.SOURCES, skia_build.run
RIDS = ["linux-x64", "linux-arm64"]
PATCHES = [ROOT / "patches" / f"{name}.patch" for name in (
    "skia-external-dawn-package", "skia-graphite-failed-pipelines", "skia-wgsl-parameter-names")]
DAWN_LIBRARY = "libwebgpu_dawn.so"
# What libSkiaSharp.so from SkiaSharp.NativeAssets.Linux needs, plus Dawn.
ALLOWED_DEPENDENCIES = {
    DAWN_LIBRARY, "libfontconfig.so.1", "libstdc++.so.6", "libm.so.6", "libc.so.6", "libpthread.so.0",
    "libdl.so.2", "librt.so.1", "ld-linux-x86-64.so.2", "ld-linux-aarch64.so.1",
}


def dawn_package(directory, version, rid, work):
    if directory is None:
        directory = work / "webgpu-packages" / version
        run(sys.executable, ROOT / "scripts/webgpu-native-bindings.py", "fetch", version, rid, directory)
        with zipfile.ZipFile(directory / f"LightStudio.WebGPU.{version}.nupkg") as package:
            package.extract(f"runtimes/{rid}/native/{DAWN_LIBRARY}", directory)
    directory = directory.resolve()
    include = directory / "dawn-api" / rid / "include"
    library = directory / "runtimes" / rid / "native" / DAWN_LIBRARY
    for path in (include / "webgpu/webgpu_cpp.h", library):
        if not path.is_file():
            raise RuntimeError(f"Missing LightStudio.WebGPU file: {path}")
    return directory, include, library


def apply_patches(skia):
    for patch in PATCHES:
        try:
            run("git", "-C", skia, "apply", "--reverse", "--check", patch)
        except subprocess.CalledProcessError:
            run("git", "-C", skia, "apply", patch)


def native_version(skia_sharp, name, kind):
    versions = (skia_sharp / "scripts/VERSIONS.txt").read_text(encoding="utf-8")
    match = re.search(rf"^{re.escape(name)}\s+{kind}\s+(\S+)\s*$", versions, re.MULTILINE)
    if match is None:
        raise RuntimeError(f"Missing {name} {kind} in SkiaSharp's VERSIONS.txt")
    return match[1]


def skia_args(skia_sharp, rid, include, library):
    # SkiaSharp's native/linux/build.cake for the same release, plus Dawn. The C++ runtime is linked
    # statically, as in the Dawn library, instead of with the libc++ of SkiaSharp's cross-build images.
    arch = rid.split("-")[1]
    options = dict(
        target_os="linux", target_cpu=arch, is_official_build=True, skia_enable_tools=False,
        skia_enable_ganesh=True, skia_enable_graphite=True, skia_enable_skottie=True,
        skia_use_vulkan=True, skia_use_dawn=True,
        skia_dawn_prebuilt_include_dir=include.as_posix(), skia_dawn_prebuilt_library=library.as_posix(),
        skia_use_harfbuzz=False, skia_use_icu=False, skia_use_partition_alloc=False,
        skia_use_dng_sdk=False, skia_use_piex=False,
    )
    for dependency in ("expat", "freetype2", "libjpeg_turbo", "libpng", "libwebp", "zlib"):
        options[f"skia_use_system_{dependency}"] = False
    options.update(
        cc=os.environ.get("CC", "clang"), cxx=os.environ.get("CXX", "clang++"),
        ar=os.environ.get("LLVM_AR", "llvm-ar"),
        linux_soname_version=native_version(skia_sharp, "libSkiaSharp", "soname"),
        extra_asmflags=[],
        extra_cflags=["-DSKIA_C_DLL", "-DHAVE_SYSCALL_GETRANDOM", "-DXML_DEV_URANDOM",
                      "-DSK_AVOID_SLOW_RASTER_PIPELINE_BLURS", "-DSK_ENABLE_LEGACY_SHADERCONTEXT",
                      "-DSK_USE_SAFE_INSET_FOR_TEXTURE_SAMPLING",
                      "-mretpoline" if arch == "x64" else "-mharden-sls=all"],
        extra_ldflags=["-fuse-ld=lld", "-static-libstdc++", "-static-libgcc",
                       "-Wl,--enable-new-dtags", "-Wl,-rpath,$ORIGIN",
                       # Relative to the output directory, externals/skia/out/<name>.
                       "-Wl,--version-script=../../../../native/linux/libSkiaSharp/libSkiaSharp.map"],
    )
    return options


def check_library(library):
    dynamic = run("readelf", "-dW", library, capture=True)
    dependencies = set(re.findall(r"\(NEEDED\).*\[([^]]+)\]", dynamic))
    if DAWN_LIBRARY not in dependencies or not dependencies <= ALLOWED_DEPENDENCIES:
        raise RuntimeError(f"Unexpected dependencies of {library}: {sorted(dependencies)}")
    if re.findall(r"\(RUNPATH\).*\[([^]]+)\]", dynamic) != ["$ORIGIN"]:
        raise RuntimeError(f"Expected an $ORIGIN RUNPATH: {library}")
    return sorted(dependencies)


def copy_toolchain_licenses(destination):
    gcc = next(Path("/usr/share/doc").glob("gcc-*/copyright"), None)
    if gcc is None:
        raise RuntimeError("Missing the GCC runtime's copyright notice")
    destination.mkdir(parents=True, exist_ok=True)
    shutil.copy2(gcc, destination / "GCC-copyright.txt")
    shutil.copy2("/usr/share/common-licenses/GPL-3", destination / "GPL-3.txt")


def main():
    parser = argparse.ArgumentParser(description="Build libSkiaSharp.so with Skia Graphite's Dawn backend")
    parser.add_argument("rid", choices=RIDS)
    parser.add_argument("--webgpu-dir", type=Path,
                        help="extracted LightStudio.WebGPU package (default: download its GitHub release)")
    parser.add_argument("--work-dir", type=Path, default=ROOT / "artifacts/build/skiasharp-webgpu")
    parser.add_argument("--output-dir", type=Path, default=ROOT / "artifacts")
    args = parser.parse_args()
    if platform.system() != "Linux" or (platform.machine() in ("aarch64", "arm64")) != args.rid.endswith("arm64"):
        parser.error(f"{args.rid} requires a matching Linux build host")
    work = args.work_dir.resolve()
    work.mkdir(parents=True, exist_ok=True)
    destination = args.output_dir.resolve() / f"skiasharp-webgpu-{args.rid}"
    shutil.rmtree(destination, ignore_errors=True)
    destination.mkdir(parents=True)

    pin = ROOT / "scripts/webgpu-native-bindings.py"
    dawn_version = run(sys.executable, pin, "version", capture=True)
    dawn, include, library = dawn_package(args.webgpu_dir, dawn_version, args.rid, work)
    skia_sharp = skia_build.checkout("skiasharp", work)
    run("git", "-C", skia_sharp, "submodule", "update", "--init", "--depth", "1", "externals/skia")
    skia = skia_sharp / "externals/skia"
    skia_build.sync_skia_deps(skia)
    skia_build.patch_fontconfig(skia)
    apply_patches(skia)

    options = skia_args(skia_sharp, args.rid, include, library)
    # One directory per Dawn version: Ninja compares times, and a package's headers can be older than the objects.
    build = skia_build.build_gn(skia, f"webgpu-{dawn_version}-{args.rid}", options, ["SkiaSharp"], skia / "bin/gn",
                                os.environ.get("JOBS", str(os.cpu_count() or 1)))
    output = destination / "libSkiaSharp.so"
    shutil.copy2(build / f"libSkiaSharp.so.{options['linux_soname_version']}", output)
    dependencies = check_library(output)
    arguments = (build / "args.gn").read_text().replace(dawn.as_posix(), "<LightStudio.WebGPU>")
    (destination / "skia-args.gn").write_text(arguments)
    skia_build.copy_licenses(skia_sharp, destination / "licenses/skiasharp")
    shutil.copy2(skia_sharp / "External-Dependency-Info.txt", destination / "licenses/skiasharp")
    (destination / "licenses/dawn").mkdir()
    shutil.copy2(dawn / "dawn-api" / args.rid / "LICENSE", destination / "licenses/dawn/LICENSE")
    copy_toolchain_licenses(destination / "licenses/toolchain")
    metadata = dict(
        rid=args.rid, skiasharp=SOURCES["skiasharp"],
        skia_commit=run("git", "-C", skia, "rev-parse", "HEAD", capture=True),
        webgpu_package=dawn_version,
        dawn_revision=run(sys.executable, pin, "version", "--field", "DawnRevision", capture=True),
        compiler=run(options["cxx"], "--version", capture=True).splitlines()[0],
        glibc=platform.libc_ver()[1], dependencies=dependencies,
    )
    (destination / "build-info.json").write_text(json.dumps(metadata, indent=2) + "\n")
    print(f"Staged {args.rid} in {destination}")


if __name__ == "__main__":
    main()
