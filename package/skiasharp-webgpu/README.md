# LightStudio.SkiaSharp.WebGPU

`libSkiaSharp.so` for SkiaSharp **4.159.0** on Linux with Skia Graphite's Dawn
(WebGPU) backend. It replaces the library from `SkiaSharp.NativeAssets.Linux`,
where `SKGraphiteContext.IsBackendAvailable(SKGraphiteBackend.Dawn)` is false.

Everything else in the stock library stays available: raster, Ganesh on OpenGL
and Vulkan, Graphite on Vulkan, PDF, Skottie, and the same exported functions.

Skia links the Dawn library of
[LightStudio.WebGPU](../webgpu/README.md) **159.0.1** instead of containing its own
copy. Managed code that calls `libwebgpu_dawn` and Skia therefore share one Dawn,
and can pass `WGPUInstance`, `WGPUDevice`, `WGPUQueue` and `WGPUTexture` handles to
each other.

## Consume

```xml
<ItemGroup>
  <PackageReference Include="SkiaSharp" Version="4.159.0" />
  <PackageReference Include="LightStudio.SkiaSharp.WebGPU" Version="4.159.0" />
</ItemGroup>
```

The package depends on exactly SkiaSharp 4.159.0 and LightStudio.WebGPU 159.0.1.
Browser projects do not need it: the WebAssembly library of SkiaSharp 4.159.0
already contains Graphite on WebGPU, but without the [fixes](#skia-fixes) below.

`SkiaSharp.NativeAssets.Linux` may stay referenced, for example through
`Avalonia.Skia`. The `buildTransitive` targets keep this package's library for the
RIDs it contains, in portable and RID-specific builds, `deps.json` and publish
output. Other RIDs, such as `linux-musl-x64`, keep the stock library, without Dawn.
Do not combine the package with the static libraries of `LightStudio.AvaloniaStatic`.

| RIDs | Requirements |
| --- | --- |
| `linux-x64`, `linux-arm64` | glibc 2.39 baseline; system fontconfig; compatible Vulkan driver and loader for Dawn |

`libSkiaSharp.so` finds `libwebgpu_dawn.so` in its own directory (`$ORIGIN`
RUNPATH). Ship a single copy: a second file at another path is loaded as a separate
Dawn, and handles are not valid across the two.

## Skia fixes

The library differs from Skia M159 in SkiaSharp 4.159.0 by these fixes. Skia's main
branch did not have the Graphite and WGSL ones in December 2026.

- `patches/skia-graphite-failed-pipelines.patch`
  - A fragment shader can be valid SkSL and still fail as WGSL, for example `clamp`
    with a constant lower bound above the upper one. On Dawn, only the draws that use
    the shader are missing. Before, `InsertRecording` crashed the process, and without
    the crash the whole recording would be lost. `InsertRecording` reports success; the
    shader and its errors go to Skia's log, and Dawn reports invalid WGSL to the
    device's uncaptured error callback. Skia keeps the result, so the shader is not
    compiled again for every frame.
  - If a pipeline cannot be created for another reason, on Dawn or Vulkan,
    `InsertRecording` returns a failure status instead of crashing. Nothing in that
    recording is reliably drawn.
- `patches/skia-wgsl-parameter-names.patch`: SkSL function parameters named like an
  intrinsic, such as `float distance`, no longer produce invalid WGSL.
- The fontconfig enumeration fix from mono/SkiaSharp#5210, as in
  `LightStudio.AvaloniaStatic`.

The browser uses SkiaSharp's stock WebAssembly library, which has none of these fixes.
Do not rely on them for shaders that also run there.

## Create a context

Create the instance, adapter, device and queue with Dawn's C API, then:

```csharp
using var backend = new SKGraphiteDawnBackendContext
{
    WgpuInstance = instance,
    WgpuDevice = device,
    WgpuQueue = queue,
};
using var context = SKGraphiteContext.CreateDawn(backend);
```

- Create the instance with the `TimedWaitAny` feature. Skia waits for pipelines,
  error scopes and synchronous submits with `wgpuInstanceWaitAny` and a timeout.
- Pass the adapter's limits as the device's `requiredLimits`. Skia uses immediates
  only when `maxImmediateSize` is at least 32.
- Use the device-lost callback to detect a lost device. Skia implements
  `SKGraphiteContext.IsDeviceLost` only for Vulkan; with Dawn it is always false.
- Device features are optional. Skia checks the device for each one it can use; the
  list is in `tools/graphite/dawn/GraphiteDawnToggles.cpp` of the Skia sources.
  Several are offered only if the instance has the `allow_unsafe_apis` toggle.
- On lavapipe (Mesa 26.3.2), do not request `FramebufferFetch` and
  `MSAARenderToSingleSampled` together: some blend modes then draw wrong colors.
  Either one alone works.

## Build

The recipe is SkiaSharp's `native/linux/build.cake` for the same release with
`skia_use_dawn=true`. `patches/skia-external-dawn-package.patch` makes Skia's GN
build take Dawn's headers and library from a package instead of building Dawn from
source. Unlike the stock library, the C++ runtime is linked statically, as in
`libwebgpu_dawn.so`. The build fails if the library needs anything beyond the stock
library's dependencies and Dawn.

SkiaSharp and Skia are pinned in `scripts/avalonia-static/sources.json`, shared with
`LightStudio.AvaloniaStatic`; Dawn is pinned in `package/webgpu/Dawn.props`. Update
this package's version and dependencies together with those pins.

```sh
docker build -f scripts/avalonia-static/linux.Dockerfile -t lightstudio-avalonia-static scripts/avalonia-static
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp -e JOBS \
  -v "$PWD:/work" -w /work lightstudio-avalonia-static \
  python3 scripts/build-skiasharp-webgpu.py linux-x64
dotnet pack package/skiasharp-webgpu/LightStudio.SkiaSharp.WebGPU.csproj -c Release \
  -o artifacts/packages -p:SkiaSharpWebGPURuntimeIdentifiers=linux-x64 \
  --source "$PWD/artifacts/build/skiasharp-webgpu/webgpu-packages/159.0.1" \
  --source https://api.nuget.org/v3/index.json
```

The script downloads the pinned LightStudio.WebGPU release into `webgpu-packages`, which
is also the package source for packing. `--webgpu-dir` selects an extracted package, such
as the one in the NuGet cache, instead. `linux-arm64` needs an
ARM64 host. Without `SkiaSharpWebGPURuntimeIdentifiers`, packing requires both RIDs.
`JOBS` defaults to the host's CPU count.

Sources, compiler and GN arguments are recorded in `build-info/<rid>/`, and license
notices are in `licenses/<rid>/`.
