using System.Text;
using Computerwelt.Unkernel.Gpu;
using Silk.NET.OpenGLES;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// The optional host GPU package (Computerwelt.Unkernel.Gpu): a headless GLES context and WebGPU
/// through Silk.NET. Each test that needs a native library returns at once, saying why, when the
/// host does not have it (libEGL and Mesa; wgpu-native with a Vulkan driver).
/// </summary>
public class HostGpuTests(ITestOutputHelper output)
{
    [Fact]
    public async Task AHeadlessGlesContext_RendersAndReadsBack()
    {
        using HeadlessGles? gles = HeadlessGles.TryCreate(out string why);
        if (gles is null)
        {
            output.WriteLine("skipped: " + why);
            return;
        }
        output.WriteLine($"{gles.EglVendorName}: {gles.Renderer}; {gles.Version}; {gles.Extensions.Count} extensions");
        Assert.StartsWith("OpenGL ES 3.", gles.Version, StringComparison.Ordinal);

        // A framebuffer of the renderer's own (no window), cleared and drawn with a GLSL ES 3.00 program, read back.
        byte[] px = await gles.RunAsync(gl =>
        {
            uint fb = gl.GenFramebuffer(), rb = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, rb);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Rgba8, 4, 4);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, fb);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, rb);
            Assert.Equal(GLEnum.FramebufferComplete, gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer));
            gl.Viewport(0, 0, 4, 4);
            gl.ClearColor(0, 0, 1, 1);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            uint vs = Shader(gl, ShaderType.VertexShader, "#version 300 es\nvoid main(){ vec2 p[3] = vec2[3](vec2(-1,-1), vec2(3,-1), vec2(-1,3)); gl_Position = vec4(p[gl_VertexID], 0, 1); }");
            uint fs = Shader(gl, ShaderType.FragmentShader, "#version 300 es\nprecision mediump float; out vec4 c; void main(){ c = gl_FragCoord.x < 2.0 ? vec4(1,0,0,1) : vec4(0,1,0,1); }");
            uint prog = gl.CreateProgram();
            gl.AttachShader(prog, vs);
            gl.AttachShader(prog, fs);
            gl.LinkProgram(prog);
            gl.GetProgram(prog, ProgramPropertyARB.LinkStatus, out int linked);
            Assert.True(linked != 0, gl.GetProgramInfoLog(prog));
            gl.UseProgram(prog);
            uint vao = gl.GenVertexArray();
            gl.BindVertexArray(vao);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
            var data = new byte[4 * 4 * 4];
            gl.ReadPixels(0, 0, 4, 4, PixelFormat.Rgba, PixelType.UnsignedByte, data.AsSpan());
            Assert.Equal(GLEnum.NoError, gl.GetError());
            return data;
        });
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, px[..4]);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, px[12..16]);
    }

    static uint Shader(GL gl, ShaderType type, string source)
    {
        uint s = gl.CreateShader(type);
        gl.ShaderSource(s, source);
        gl.CompileShader(s);
        gl.GetShader(s, ShaderParameterName.CompileStatus, out int ok);
        Assert.True(ok != 0, gl.GetShaderInfoLog(s));
        return s;
    }

    [Fact]
    public void WebGpu_HasAnAdapter_WhereTheHostGivesOne()
    {
        WebGpuAdapter? a = WebGpuProbe.Probe(out string why);
        if (a is null)
        {
            output.WriteLine("skipped: " + why);
            return;
        }
        output.WriteLine($"{a.Name} ({a.Vendor}; {a.Driver}): {a.Backend}, {a.Type}; {string.Join(", ", a.Features)}");
        Assert.NotEmpty(a.Name);
    }

    static byte[] Module(params (string Module, string Name)[] imports)
    {
        var imp = new List<byte>();
        imp.AddRange(WasmBuilder.Uleb(imports.Length));
        foreach ((string m, string n) in imports)
        {
            foreach (string s in new[] { m, n })
            {
                imp.AddRange(WasmBuilder.Uleb(Encoding.UTF8.GetByteCount(s)));
                imp.AddRange(Encoding.UTF8.GetBytes(s));
            }
            imp.Add(0);
            imp.Add(0);
        }
        var b = new List<byte> { 0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, 1, 4, 1, 0x60, 0, 0, 2 };
        b.AddRange(WasmBuilder.Uleb(imp.Count));
        b.AddRange(imp);
        return [.. b];
    }

    [Fact]
    public void VirglImports_AreMappedOntoSilkNet()
    {
        VirglImportReport r = VirglImports.Analyze(Module(("env", "glClear"), ("env", "kw_glBufferData"), ("env", "glMadeUp"), ("env", "glUniform4fv"), ("env", "glClipControlEXT"),
            ("env", "emscripten_webgl_get_current_context"), ("wasi_snapshot_preview1", "fd_write")));
        Assert.Equal(["glClear", "kw_glBufferData", "glUniform4fv"], r.Covered);
        Assert.Equal(["glClipControlEXT"], r.Extensions);
        Assert.Equal(["glMadeUp"], r.Missing);
        Assert.Equal(["env.emscripten_webgl_get_current_context", "wasi_snapshot_preview1.fd_write"], r.Other);

        // Upstream's own module, where a host points at it (the SDK's dist/virgl.wasm; not vendored here).
        if (Environment.GetEnvironmentVariable("COMPUTERWELT_VIRGL_WASM") is { Length: > 0 } path && File.Exists(path))
        {
            VirglImportReport v = VirglImports.Analyze(File.ReadAllBytes(path));
            output.WriteLine($"{v.Imports.Count} imports, {v.Gl.Count} GL: {v.Covered.Count} covered by Silk.NET.OpenGLES's GL; extensions: {string.Join(", ", v.Extensions)}; missing: {string.Join(", ", v.Missing)}");
            output.WriteLine("other: " + string.Join(", ", v.Other));
            Assert.NotEmpty(v.Gl);
        }
    }
}
