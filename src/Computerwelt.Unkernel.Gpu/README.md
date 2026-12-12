# Computerwelt.Unkernel.Gpu

Optional. The native GPU ground a host stands its renderer on, for the Linux sandbox's
virtio-gpu (`IGpuBackend`), guest GL (`IVtestRenderer`, vsock 1019) and guest Vulkan
(`IVulkanRenderer`, vsock 1018) links, all of which `Computerwelt.Unkernel` defines without any
native dependency. Upstream's renderers run on the browser's WebGL2 and WebGPU; this package is
where their .NET counterparts come from, through [Silk.NET](https://github.com/dotnet/Silk.NET).

| Part | What it is |
|---|---|
| `HeadlessGles` | an OpenGL ES 3 context with no display server: EGL on Mesa's surfaceless platform (`EGL_MESA_platform_surfaceless`, `EGL_KHR_surfaceless_context`, `EGL_KHR_no_config_context`), on a thread of its own (`RunAsync`), calls through `Silk.NET.OpenGLES` |
| `WebGpuProbe` | the WebGPU adapter `Silk.NET.WebGPU` finds through wgpu-native |
| `VirglImports` | maps a wasm module's GL imports (upstream's `virgl.wasm`) onto `Silk.NET.OpenGLES`: what a port would have to write by hand |

## What a host installs

Nothing native ships in this package, and nothing is loaded until the host calls `TryCreate` or
`Probe`. A guest or a script can neither load a library nor choose its path; the names are fixed
(`libEGL.so.1`; wgpu-native through .NET's own native probing), and the search path is the host
process's.

- GLES: `libEGL.so.1` and Mesa's EGL driver and GLES library (Debian/Ubuntu: `libegl1`,
  `libegl-mesa0`, `libgles2`; Mesa's `libgl1-mesa-dri`/`mesa-libgallium` for llvmpipe). With no
  GPU, Mesa renders on the CPU (llvmpipe); with one, its driver does.
- WebGPU: wgpu-native, from the NuGet package `Silk.NET.WebGPU.Native.WGPU` (about 70 MB for every
  platform, 7.7 MB for linux-x64), and a Vulkan driver under it: on a server with no GPU, Mesa's
  lavapipe (`mesa-vulkan-drivers`).

Measured on this repository's Linux build machine (Ubuntu 24.04, no GPU, no display, Mesa 25.2.8):
`HeadlessGles` gives "OpenGL ES 3.2 Mesa 25.2.8" on "llvmpipe (LLVM 20.1.2, 256 bits)", 159
extensions, and draws and reads back with a GLSL ES 3.00 program; `WebGpuProbe` gives llvmpipe
through Vulkan (lavapipe), a CPU adapter with `ShaderF16`, `TimestampQuery`,
`IndirectFirstInstance`, BC textures and the native extras. Without the libraries the tests in
`Computerwelt.Unkernel.Tests` (`HostGpuTests`) say why and pass.

## The evaluation: Silk.NET in place of WebGL2 and WebGPU

**Guest GL.** Upstream's renderer is virglrenderer compiled to wasm with emscripten (`virgl.wasm`
and `virgl.mjs`, the SDK's `dist/`; not vendored here). Its imports, read by `VirglImports` from
the 2026-12 release: 185 in all, 166 of them GL. 158 are core OpenGL ES 3.x entry points with a
`Silk.NET.OpenGLES.GL` method (12 of those are `kw_gl*`, kw_virgl.c's wrappers of buffer,
draw, transform-feedback and `glGetString` calls around WebGL's rules, which natively are plain
GLES calls); 4 are extensions with a Silk.NET extension
package (`glFramebufferTexture3DOES`, `glClipControlEXT`, `glPolygonOffsetClampEXT`,
`glQueryCounterEXT`); 4 are not in GLES or are EXT entry points emscripten exposes unsuffixed
(`glFramebufferTexture3D`, `glDrawArraysInstancedBaseInstance`,
`glDrawElementsInstancedBaseInstance`, `glDrawElementsInstancedBaseVertexBaseInstance`: virgl
calls them only when its caps say the host has them). The other 19 are emscripten's context calls
(`emscripten_webgl_*`), a clock, `emscripten_resize_heap`, and WASI and syscall stubs
(`fd_write` for its log; `__syscall_openat`, `ioctl`, `fcntl`, `poll`, which a port answers with
ENOENT/ENOSYS, never with a host file). The module's own interface is small and C:
`kw_virgl_init/open/feed/poll/state/reply_ptr/reply_len/consume/close` for vtest clients and
`kw_vgpu_command/capset/format/fence/present/read` for virtio-gpu 3D.

So the feasible route is: run `virgl.wasm` in this repository's WebAssembly engine
(`Computerwelt.WebAssembly`), with a host function per GL import that translates the module's
heap pointers and calls `Silk.NET.OpenGLES` on a `HeadlessGles` context; port `virgl.mjs`'s
`Renderer` (a few hundred lines: clients, parked busy-waits polled until their fences retire) as
an `IVtestRenderer`, and `gl-gpu.ts`'s `VirglGpuBackend` (the packed 3D transfers) as an
`IGpuBackend`. emscripten's GL layer keeps WebGL objects in tables of its own; natively the
names are GL's own, so most imports are one call. What is not mechanical: queries that write
strings or arrays into the wasm heap (`glGetString`, `glGetIntegerv`, `glGetProgramInfoLog`),
`glShaderSource`'s pointer arrays, and the places kw_virgl.c works around WebGL (readbacks,
buffer mapping), which GLES 3.2 does natively. Not done here: the module is a build artifact of
upstream's (virglrenderer and its patches under `gl/wasm`, which `VENDORED.md` leaves out), so
it would have to be vendored or built first, and the work is of the size of `Computerwelt.Playwright`.
The sandbox property it keeps is upstream's: the guest's command streams are parsed inside the
wasm engine; only GL calls reach the native driver (as WebGL's reach the browser's).

The alternative, a native virglrenderer (`libvirglrenderer1`, as QEMU uses) behind `IGpuBackend`
by P/Invoke, needs no Silk.NET and no wasm, but parses the guest's command streams in native code
in the host process. It is the faster route and the weaker sandbox; QEMU moves it to a process of
its own (vhost-user-gpu) for that reason, which this repository's rule against starting
processes rules out.

**Guest Vulkan.** Upstream's renderer (`vk-host.ts`, `vk-exec.ts`, about 4,100 lines) replays the
guest ICD's Vulkan subset (vk/PROTOCOL.md, not vendored) on a WebGPU device, and translates SPIR-V
to WGSL with `kwvk-naga.wasm` (naga; no imports at all: `kwvk_alloc`, `kwvk_free`,
`kwvk_translate`, so it runs in this repository's engine as is). Silk.NET.WebGPU over
wgpu-native is the same API as the browser's (webgpu.h), and wgpu takes WGSL, so the port is a
translation of those two files from WebGPU-in-JS to webgpu.h-in-C#: feasible, large, and only
worth it with the guest ICD, which the embedded kernel lacks (`KW_VK=0`). `Silk.NET.Vulkan`
would be the shorter road for a renderer written afresh (the guest speaks Vulkan already), but
then the protocol is all that is shared with upstream.

**Contexts.** Silk.NET 2.x has no EGL binding (`Silk.NET.EGL` stopped at 1.9); its windowing
(GLFW, SDL) needs a display. The surfaceless context here is a few EGL calls by function pointer,
and `GL.GetApi(eglGetProcAddress)` hands the entry points to Silk.NET.
