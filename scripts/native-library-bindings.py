#!/usr/bin/env python3

import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import shlex
import shutil
import struct
import subprocess


REPO = Path(__file__).resolve().parent.parent
LIBRARIES = {
    "sdl3": {"package": "LightStudio.SDL3", "source": "sdl", "stem": "SDL3", "pkgConfig": "sdl3.pc",
             "headers": ("SDL3/SDL.h", "SDL3/SDL_version.h")},
    "opus": {"package": "LightStudio.Opus", "source": "opus", "stem": "opus", "pkgConfig": "opus.pc",
             "headers": ("opus/opus.h", "opus/opus_multistream.h", "opus/opus_projection.h")},
    "zstd": {"package": "LightStudio.Zstd", "source": "zstd", "stem": "zstd", "pkgConfig": "libzstd.pc",
             "headers": ("zstd.h", "zdict.h", "zstd_errors.h")},
}
RIDS = ("android-arm64", "android-x64", "win-x64", "win-arm64", "osx-arm64", "ios-arm64", "iossimulator-arm64",
        "browser-wasm")
WASM_PROFILES = ("browser-wasm-em3", "browser-wasm-mt-em3", "browser-wasm-em6", "browser-wasm-mt-em6")
SHARED_SUFFIXES = (".so", ".dll", ".dylib")
NATIVE_SUFFIXES = SHARED_SUFFIXES + (".a", ".lib")
WINDOWS_CRT = re.compile(r"^(vcruntime|msvcp|ucrtbase|api-ms-win-crt-)", re.IGNORECASE)


def digest(path):
    hasher = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            hasher.update(chunk)
    return hasher.hexdigest()


def fingerprint(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True).encode()).hexdigest()


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n")
    temporary.replace(path)


def run(*command, **kwargs):
    return subprocess.check_output(command, text=True, **kwargs).strip()


def definitions(text):
    return dict(re.findall(r"^#define[ \t]+(\w+)(?:[ \t]+(.*))?$", text, re.MULTILINE))


def package_file(path, logical):
    return {"path": logical, "sha256": digest(path)}


def pkg_config(path):
    fields = {}
    for line in path.read_text().splitlines():
        match = re.match(r"^([A-Za-z.]+):\s*(.*)$", line)
        if match:
            fields[match[1]] = match[2]
    return fields


def link_inputs(fields, library):
    tokens = shlex.split(fields.get("Libs", "")) + shlex.split(fields.get("Libs.private", ""))
    own = {library.lower(), f"{library.lower()}-static"}
    system, frameworks, weak, arguments = [], [], [], []
    index = 0
    while index < len(tokens):
        token = tokens[index]
        if token in ("-framework", "-weak_framework"):
            index += 1
            (weak if token == "-weak_framework" else frameworks).append(tokens[index])
        elif token.startswith(("-Wl,-framework,", "-Wl,-weak_framework,")):
            (weak if "weak" in token else frameworks).append(token.rsplit(",", 1)[1])
        elif token.startswith("-l") and token[2:].lower() not in own:
            system.append(token[2:])
        elif not token.startswith(("-l", "-L", "-I")):
            arguments.append(token)
        index += 1
    return [list(dict.fromkeys(names)) for names in (system, frameworks, weak, arguments)]


def native_directory(rid, profile, shared):
    if shared or rid.startswith(("ios-", "iossimulator-")):
        return f"runtimes/{rid}/native"
    if rid == "browser-wasm":
        return f"static/{profile.removeprefix('browser-')}"
    return f"static/{rid}"


def pe_identity(path, architecture):
    data = path.read_bytes()
    if data[:2] != b"MZ":
        raise ValueError(f"Not a PE library: {path}")
    header = struct.unpack_from("<I", data, 0x3C)[0]
    if data[header:header + 4] != b"PE\0\0":
        raise ValueError(f"Not a PE library: {path}")
    machine, sections = struct.unpack_from("<HH", data, header + 4)
    if machine != (0xAA64 if architecture == "arm64" else 0x8664):
        raise ValueError(f"PE architecture mismatch for {architecture}: {path}")
    optional = header + 24
    optional_size = struct.unpack_from("<H", data, header + 20)[0]
    export_rva = struct.unpack_from("<I", data, optional + 112)[0]
    table = optional + optional_size

    def offset(rva):
        for index in range(sections):
            entry = table + index * 40
            size, address, _, raw = struct.unpack_from("<IIII", data, entry + 8)
            if address <= rva < address + max(size, 1):
                return raw + rva - address
        raise ValueError(f"PE address outside sections: {path}")

    if export_rva == 0:
        raise ValueError(f"PE library has no exports: {path}")
    name = offset(struct.unpack_from("<I", data, offset(export_rva) + 12)[0])
    return data[name:data.index(b"\0", name)].decode()


def inspect(path, rid, shared, compiler):
    architecture = "wasm32" if rid == "browser-wasm" else rid.split("-")[-1]
    if not shared:
        if path.read_bytes()[:8] != b"!<arch>\n":
            raise ValueError(f"Not a static archive: {path}")
        if rid.startswith(("ios-", "iossimulator-")):
            if run("xcrun", "lipo", "-archs", str(path)) != "arm64":
                raise ValueError(f"Expected an arm64 archive: {path}")
            platforms = set(re.findall(r"^\s*platform (\S+)", run("xcrun", "otool", "-l", str(path)), re.MULTILINE))
            expected = {"7", "IOSSIMULATOR"} if rid.startswith("iossimulator-") else {"2", "IOS"}
            if not platforms or not platforms <= expected:
                raise ValueError(f"Archive platform mismatch for {rid}: {sorted(platforms)}")
        return ("COFF" if rid.startswith("win-") else "archive"), None, []
    if rid.startswith("win-"):
        identity = pe_identity(path, architecture)
        dependencies = re.findall(r"^\s*Name: (.+)$", run("llvm-readobj", "--coff-imports", str(path)), re.MULTILINE)
        if any(WINDOWS_CRT.match(name) for name in dependencies):
            raise ValueError(f"Expected the static MSVC runtime, found {dependencies}: {path}")
        return "PE", identity, dependencies
    if rid.startswith("osx-"):
        if run("xcrun", "lipo", "-archs", str(path)) != "arm64":
            raise ValueError(f"Expected an arm64 Mach-O library: {path}")
        identity = run("xcrun", "otool", "-D", str(path)).splitlines()[1].strip()
        if identity != f"@rpath/{path.name}":
            raise ValueError(f"Expected the install name @rpath/{path.name}, found {identity}")
        dependencies = [line.strip().split(" (", 1)[0] for line in run("xcrun", "otool", "-L", str(path)).splitlines()[1:]]
        return "Mach-O", identity, [name for name in dependencies if name != identity]
    elf = path.read_bytes()[:20]
    if elf[:6] != b"\x7fELF\x02\x01" or struct.unpack_from("<H", elf, 18)[0] != (183 if architecture == "arm64" else 62):
        raise ValueError(f"Not a little-endian ELF64 library for {rid}: {path}")
    readelf = str(Path(compiler[0]).with_name("llvm-readelf"))
    dynamic = run(readelf, "-dW", str(path))
    soname = re.search(r"\(SONAME\).*\[([^]]+)\]", dynamic)
    if soname is None or soname[1] != path.name:
        raise ValueError(f"Expected the SONAME {path.name}: {path}")
    dependencies = re.findall(r"\(NEEDED\).*\[([^]]+)\]", dynamic)
    if "libc++_shared.so" in dependencies:
        raise ValueError(f"Expected the static C++ runtime: {path}")
    alignments = [int(line.split()[-1], 16) for line in run(readelf, "-lW", str(path)).splitlines()
                  if line.strip().startswith("LOAD")]
    if not alignments or min(alignments) < 16384:
        raise ValueError(f"Expected 16 KB segment alignment: {path}")
    return "ELF", soname[1], dependencies


def upstream(spec, version):
    source = REPO / spec["source"]
    url = run("git", "-C", str(REPO), "config", "-f", ".gitmodules", f"submodule.{spec['source']}.url")
    return {spec["source"]: {"version": version, "url": url, "revision": run("git", "-C", str(source), "rev-parse", "HEAD"),
                             "dirty": bool(run("git", "-C", str(source), "status", "--porcelain", "--untracked-files=no"))}}


def stage(args):
    spec = LIBRARIES[args.library]
    artifact = args.artifact.resolve()
    rid = "browser-wasm" if args.rid.startswith("browser-wasm") else args.rid
    compiler = shlex.split(args.compiler)
    flags = shlex.split(args.flags)
    predefined = definitions(run(*compiler, *flags, "-dM", "-E", "-x", "c", "-", input=""))
    architecture = "wasm32" if rid == "browser-wasm" else rid.split("-")[-1]
    expected_macro = {"arm64": "__aarch64__", "x64": "__x86_64__", "wasm32": "__wasm32__"}[architecture]
    os_macro = {"android": "__ANDROID__", "win": "_WIN32", "osx": "__APPLE__", "ios": "__APPLE__",
                "iossimulator": "__APPLE__", "browser": "__EMSCRIPTEN__"}[rid.split("-")[0]]
    if expected_macro not in predefined or os_macro not in predefined:
        raise ValueError(f"Compiler target does not match {args.rid}")
    if ("__EMSCRIPTEN_PTHREADS__" in predefined) != (args.rid == "browser-wasm-mt"):
        raise ValueError(f"Compiler threading does not match {args.rid}")

    root = f"native-bindings/profiles/{args.profile}"
    profile_root = artifact / root
    if profile_root.exists():
        shutil.rmtree(profile_root)
    include = profile_root / "include"
    shutil.copytree(args.include, include)
    for required in spec["headers"]:
        if not (include / required).is_file():
            raise ValueError(f"Missing installed public header: {required}")
    run(*compiler, *flags, f"-I{include}", "-fsyntax-only", "-x", "c", "-",
        input="".join(f'#include "{header}"\n' for header in spec["headers"]))
    headers = [package_file(path, f"{root}/include/{path.relative_to(include).as_posix()}")
               for path in sorted(include.rglob("*.h"))]

    configuration = []
    for source in args.configuration:
        destination = profile_root / "configuration" / source.name
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, destination)
        configuration.append(package_file(destination, f"{root}/configuration/{source.name}"))
    fields = pkg_config(next(path for path in args.configuration if path.name == spec["pkgConfig"]))
    version = fields["Version"]

    libraries = []
    for source in sorted(artifact.iterdir()):
        if source.suffix not in NATIVE_SUFFIXES:
            continue
        shared = source.suffix in SHARED_SUFFIXES
        binary_format, identity, dependencies = inspect(source, rid, shared, compiler)
        library = package_file(source, f"{native_directory(rid, args.profile, shared)}/{source.name}")
        library.update({"id": source.stem.removeprefix("lib"), "role": "shared" if shared else "implementation-archive",
                        "architecture": architecture, "format": binary_format,
                        "runtimeIdentity": source.name if shared else None, "dependencies": dependencies,
                        "symbolIndex": "extract-from-asset"})
        libraries.append(library)
    roles = {library["role"] for library in libraries}
    if "implementation-archive" not in roles:
        raise ValueError(f"No static archive for {args.profile}")
    system_libraries, frameworks, weak_frameworks, linker_arguments = link_inputs(fields, spec["stem"])

    toolchain = run(*compiler, "--version").splitlines()[0]
    profile = {
        "id": args.profile,
        "abi": {"triple": run(*compiler, *flags, "-dumpmachine"), "runtimeIdentifier": rid,
                "operatingSystem": "emscripten" if rid == "browser-wasm" else rid.split("-")[0], "architecture": architecture,
                "endianness": "big" if predefined.get("__BYTE_ORDER__") == "__ORDER_BIG_ENDIAN__" else "little",
                "pointerSize": int(predefined["__SIZEOF_POINTER__"]), "longSize": int(predefined["__SIZEOF_LONG__"]),
                "sizeTSize": int(predefined["__SIZEOF_SIZE_T__"]), "charSigned": "__CHAR_UNSIGNED__" not in predefined,
                "callingConvention": "platform-c"},
        "toolchain": {"compiler": toolchain, "language": "c", "arguments": flags, "predefinedMacros": predefined},
        "sysroot": {"kind": args.sysroot_kind, "version": args.sysroot_version, "redistributed": False},
        "includeRoots": [f"{root}/include"],
        "defines": [flag[2:] for flag in flags if flag.startswith("-D")],
        "undefines": [flag[2:] for flag in flags if flag.startswith("-U")],
        "headers": headers,
        "headerTreeSha256": fingerprint(headers),
        "configuration": configuration,
        "libraries": libraries,
        "upstream": upstream(spec, version),
        "features": {"linkage": "both" if "shared" in roles else "static"},
        "link": {"archives": [library["path"] for library in libraries if library["role"] == "implementation-archive"],
                 "systemLibraries": system_libraries, "frameworks": frameworks, "weakFrameworks": weak_frameworks,
                 "linkerArguments": linker_arguments,
                 "wholeArchive": False, "importToken": "__Internal",
                 "backend": "wasm-native" if rid == "browser-wasm" else "platform-native",
                 "maxPageSize": 16384 if rid.startswith("android-") else None},
        "licenses": "licenses/",
    }
    if rid == "browser-wasm":
        profile["wasm"] = {"emscriptenVersion": run(*compiler, "-dumpversion"), "memoryModel": "wasm32",
                           "threads": "-pthread" in flags, "simd": "simd128", "exceptions": "toolchain-default",
                           "linkFlavor": "emscripten"}
    profile["nativeBuildId"] = fingerprint(profile)
    write_json(profile_root / "profile.json", profile)

    source = profile["upstream"][spec["source"]]
    options = next(path for path in args.configuration if path.name == "cmake-options.txt").read_text()
    (artifact / "build-info.txt").write_text(
        f"{spec['package']} native build\nUpstream: {source['url']} {version} ({source['revision']})\n"
        f"RID: {args.rid}\nProfile: {args.profile}\nLinkage: {profile['features']['linkage']}\n"
        f"Compiler: {toolchain}\nSysroot: {args.sysroot_kind} {args.sysroot_version}\n"
        f"System libraries: {' '.join(system_libraries) or '-'}\nFrameworks: {' '.join(frameworks) or '-'}\n"
        f"Weak frameworks: {' '.join(weak_frameworks) or '-'}\n"
        f"CMake configuration:\n{options}")
    print(f"Recorded {args.profile}: {len(headers)} headers, {len(libraries)} libraries")


def manifest(args):
    spec = LIBRARIES[args.library]
    rids = args.rids.split(";")
    if not rids or len(set(rids)) != len(rids) or any(rid not in RIDS for rid in rids):
        raise ValueError(f"Unsupported or duplicate RIDs: {args.rids}")
    profiles = {}
    assets = {}
    revisions = set()
    for rid in rids:
        for name in WASM_PROFILES if rid == "browser-wasm" else (rid,):
            artifact = (args.artifacts / f"{args.library}-{name}").resolve()
            profile_root = artifact / f"native-bindings/profiles/{name}"
            profile = json.loads((profile_root / "profile.json").read_text())
            identity = {key: value for key, value in profile.items() if key != "nativeBuildId"}
            if (profile["id"] != name or profile["abi"]["runtimeIdentifier"] != rid
                    or fingerprint(identity) != profile["nativeBuildId"]
                    or fingerprint(profile["headers"]) != profile["headerTreeSha256"]):
                raise ValueError(f"Profile identity/hash mismatch: {profile_root}")
            revisions.add(json.dumps(profile["upstream"], sort_keys=True))
            root = f"native-bindings/profiles/{name}/"
            native = {f"{native_directory(rid, name, path.suffix in SHARED_SUFFIXES)}/{path.name}": path
                      for path in artifact.iterdir() if path.suffix in NATIVE_SUFFIXES}
            if {library["path"] for library in profile["libraries"]} != set(native):
                raise ValueError(f"Packed native assets differ from the {name} profile: {sorted(native)}")
            for entry in profile["headers"] + profile["configuration"] + profile["libraries"]:
                logical = PurePosixPath(entry["path"])
                if logical.is_absolute() or ".." in logical.parts or "\\" in entry["path"]:
                    raise ValueError(f"Unsafe package path: {logical}")
                source = profile_root / entry["path"][len(root):] if entry["path"].startswith(root) else native.get(entry["path"])
                if (source is None or source.is_symlink() or not source.resolve().is_relative_to(artifact)
                        or digest(source) != entry["sha256"]):
                    raise ValueError(f"Unsafe source or hash mismatch: {entry['path']}")
                if entry["path"] in assets:
                    raise ValueError(f"Duplicate package asset: {logical}")
                assets[entry["path"]] = entry["sha256"]
            profiles[name] = profile
    if len(revisions) != 1:
        raise ValueError(f"Profiles were built from different {spec['source']} sources: {sorted(revisions)}")
    write_json(args.output, {
        "schemaVersion": 1,
        "status": "prototype",
        "package": {"id": spec["package"], "version": args.version},
        "profiles": profiles,
        "contentSha256": fingerprint(assets),
        "extractionRequired": ["symbol-index", "recursive-system-header-dependencies", "frontend-abi-conformance"],
    })
    print(f"Validated {len(profiles)} {spec['package']} profiles and {len(assets)} assets: {args.output}")


def main():
    parser = argparse.ArgumentParser(description="Capture and validate exact-build SDL3, Opus and Zstd header profiles")
    commands = parser.add_subparsers(dest="command", required=True)
    capture = commands.add_parser("stage")
    capture.add_argument("library", choices=LIBRARIES)
    capture.add_argument("artifact", type=Path)
    capture.add_argument("rid", choices=RIDS[:-1] + ("browser-wasm", "browser-wasm-mt"))
    capture.add_argument("profile")
    capture.add_argument("--include", type=Path, required=True)
    capture.add_argument("--compiler", required=True)
    capture.add_argument("--flags", default="")
    capture.add_argument("--sysroot-kind", required=True)
    capture.add_argument("--sysroot-version", required=True)
    capture.add_argument("--configuration", type=Path, nargs="+", required=True)
    aggregate = commands.add_parser("manifest")
    aggregate.add_argument("library", choices=LIBRARIES)
    aggregate.add_argument("artifacts", type=Path)
    aggregate.add_argument("output", type=Path)
    aggregate.add_argument("--version", required=True)
    aggregate.add_argument("--rids", default=";".join(RIDS))
    args = parser.parse_args()
    (stage if args.command == "stage" else manifest)(args)


if __name__ == "__main__":
    main()
