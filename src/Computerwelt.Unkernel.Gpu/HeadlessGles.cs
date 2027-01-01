// A headless OpenGL ES 3 context: EGL on Mesa's surfaceless platform
// (EGL_MESA_platform_surfaceless, EGL_KHR_surfaceless_context,
// EGL_KHR_no_config_context), so it needs no display server, no window and no
// GPU (Mesa's llvmpipe renders on the CPU; a real GPU's driver renders there
// when present), and Silk.NET.OpenGLES for the calls. It stands where
// upstream's WebGL2 context on an OffscreenCanvas does (graphics/js/gl.ts).
//
// Native libraries are the host's, loaded only when the host calls TryCreate:
// libEGL.so.1 by that fixed name (the system's loader search path, which only
// the host's own environment sets), and the GLES entry points through
// eglGetProcAddress. Nothing a guest or a script sends can load a library or
// choose its path. A GL context is bound to one thread, so every call runs on
// the context's own thread (RunAsync).
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Silk.NET.OpenGLES;

namespace Computerwelt.Unkernel.Gpu;

/// <summary>A headless OpenGL ES 3 context on its own thread (EGL surfaceless); <see cref="TryCreate"/> makes one.</summary>
public sealed unsafe class HeadlessGles : IDisposable
{
    const int EglExtensions = 0x3055, EglVendor = 0x3053, EglVersion = 0x3054;
    const int EglPlatformSurfacelessMesa = 0x31DD;
    const int EglOpenGlEsApi = 0x30A0;
    const int EglContextMajorVersion = 0x3098, EglContextMinorVersion = 0x30FB, EglNone = 0x3038;
    const int EglSuccess = 0x3000;

    /// <summary>The EGL library a host must have (Debian/Ubuntu: libegl1 with libegl-mesa0, and libgles2).</summary>
    public const string EglLibrary = "libEGL.so.1";

    sealed class Egl
    {
        public nint Lib;
        public delegate* unmanaged<byte*, nint> GetProcAddress;
        public delegate* unmanaged<nint, int, byte*> QueryString;
        public delegate* unmanaged<int, nint, nint*, nint> GetPlatformDisplay;
        public delegate* unmanaged<nint, int*, int*, int> Initialize;
        public delegate* unmanaged<int, int> BindApi;
        public delegate* unmanaged<nint, nint, nint, int*, nint> CreateContext;
        public delegate* unmanaged<nint, nint, nint, nint, int> MakeCurrent;
        public delegate* unmanaged<nint, nint, int> DestroyContext;
        public delegate* unmanaged<nint, int> Terminate;
        public delegate* unmanaged<int> ReleaseThread;
        public delegate* unmanaged<int> GetError;
    }

    readonly Egl _egl;
    readonly nint _display, _context;
    readonly Thread _thread;
    readonly BlockingCollection<Action> _work = new();
    int _disposed;

    HeadlessGles(Egl egl, nint display, nint context, Thread thread, GL gl, string eglVendor)
    {
        _egl = egl;
        _display = display;
        _context = context;
        _thread = thread;
        Gl = gl;
        EglVendorName = eglVendor;
    }

    /// <summary>The GLES API, current only on the context's thread: use it inside <see cref="RunAsync{T}"/>.</summary>
    public GL Gl { get; }

    /// <summary>EGL's vendor ("Mesa Project").</summary>
    public string EglVendorName { get; }

    /// <summary>GL_RENDERER (e.g. "llvmpipe (LLVM 20.1.2, 256 bits)").</summary>
    public string Renderer { get; private set; } = "";

    /// <summary>GL_VERSION (e.g. "OpenGL ES 3.2 Mesa 25.2.8").</summary>
    public string Version { get; private set; } = "";

    /// <summary>GL_EXTENSIONS, one by one.</summary>
    public IReadOnlyList<string> Extensions { get; private set; } = [];

    /// <summary>
    /// Makes the context, on a thread of its own; null and why not when this host cannot (no
    /// libEGL, no surfaceless platform, no GLES 3 context). Host code: call it from the host,
    /// never on a guest's or a script's behalf.
    /// </summary>
    public static HeadlessGles? TryCreate(out string why)
    {
        why = "";
        if (!OperatingSystem.IsLinux())
        {
            why = "EGL's surfaceless platform is Mesa's, on Linux";
            return null;
        }
        if (!NativeLibrary.TryLoad(EglLibrary, out nint lib))
        {
            why = $"no {EglLibrary} (install libegl1 and libegl-mesa0, and libgles2)";
            return null;
        }
        var egl = new Egl { Lib = lib };
        nint Sym(string name) => NativeLibrary.TryGetExport(lib, name, out nint p) ? p : 0;
        egl.GetProcAddress = (delegate* unmanaged<byte*, nint>)Sym("eglGetProcAddress");
        egl.QueryString = (delegate* unmanaged<nint, int, byte*>)Sym("eglQueryString");
        egl.Initialize = (delegate* unmanaged<nint, int*, int*, int>)Sym("eglInitialize");
        egl.BindApi = (delegate* unmanaged<int, int>)Sym("eglBindAPI");
        egl.CreateContext = (delegate* unmanaged<nint, nint, nint, int*, nint>)Sym("eglCreateContext");
        egl.MakeCurrent = (delegate* unmanaged<nint, nint, nint, nint, int>)Sym("eglMakeCurrent");
        egl.DestroyContext = (delegate* unmanaged<nint, nint, int>)Sym("eglDestroyContext");
        egl.Terminate = (delegate* unmanaged<nint, int>)Sym("eglTerminate");
        egl.ReleaseThread = (delegate* unmanaged<int>)Sym("eglReleaseThread");
        egl.GetError = (delegate* unmanaged<int>)Sym("eglGetError");
        if (egl.GetProcAddress == null || egl.QueryString == null || egl.Initialize == null || egl.CreateContext == null || egl.MakeCurrent == null)
        {
            why = $"{EglLibrary} lacks the EGL 1.4 entry points";
            return null;
        }
        string clientExt = Str(egl.QueryString(0, EglExtensions));
        if (!clientExt.Contains("EGL_MESA_platform_surfaceless", StringComparison.Ordinal))
        {
            why = "EGL has no surfaceless platform (EGL_MESA_platform_surfaceless): is libegl-mesa0 installed?";
            return null;
        }
        egl.GetPlatformDisplay = (delegate* unmanaged<int, nint, nint*, nint>)Proc(egl, "eglGetPlatformDisplayEXT");
        if (egl.GetPlatformDisplay == null)
        {
            why = "EGL has no eglGetPlatformDisplayEXT";
            return null;
        }

        // The context is made, and stays current, on its own thread.
        var ready = new TaskCompletionSource<HeadlessGles?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string reason = "";
        var thread = new Thread(() =>
        {
            HeadlessGles? made = null;
            try
            {
                nint dpy = egl.GetPlatformDisplay(EglPlatformSurfacelessMesa, 0, null);
                int major, minor;
                if (dpy != 0) lock (s_displays) s_displays[dpy] = s_displays.GetValueOrDefault(dpy) + 1;
                if (dpy == 0 || egl.Initialize(dpy, &major, &minor) == 0)
                {
                    if (dpy != 0) lock (s_displays) s_displays[dpy]--;
                    reason = $"eglInitialize on the surfaceless platform failed (0x{egl.GetError():x})";
                    ready.SetResult(null);
                    return;
                }
                string dext = Str(egl.QueryString(dpy, EglExtensions));
                if (!dext.Contains("EGL_KHR_surfaceless_context", StringComparison.Ordinal) || !dext.Contains("EGL_KHR_no_config_context", StringComparison.Ordinal))
                {
                    reason = "EGL lacks EGL_KHR_surfaceless_context or EGL_KHR_no_config_context";
                    Release(egl, dpy);
                    ready.SetResult(null);
                    return;
                }
                egl.BindApi(EglOpenGlEsApi);
                int* attrs = stackalloc int[] { EglContextMajorVersion, 3, EglContextMinorVersion, 0, EglNone };
                nint ctx = egl.CreateContext(dpy, 0, 0, attrs);
                if (ctx == 0 || egl.MakeCurrent(dpy, 0, 0, ctx) == 0)
                {
                    reason = $"no OpenGL ES 3 context (0x{egl.GetError():x})";
                    if (ctx != 0) egl.DestroyContext(dpy, ctx);
                    Release(egl, dpy);
                    ready.SetResult(null);
                    return;
                }
                GL gl = GL.GetApi(name => Proc(egl, name));
                var self = new HeadlessGles(egl, dpy, ctx, Thread.CurrentThread, gl, Str(egl.QueryString(dpy, EglVendor)))
                {
                    Renderer = gl.GetStringS(StringName.Renderer) ?? "",
                    Version = gl.GetStringS(StringName.Version) ?? "",
                    Extensions = (gl.GetStringS(StringName.Extensions) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries),
                };
                made = self;
                ready.SetResult(self);
            }
            catch (Exception e)
            {
                // A driver that throws while the context is made: no context, and nobody left waiting.
                reason = "making the OpenGL ES context failed: " + e.Message;
                ready.TrySetResult(null);
                return;
            }
            made.Loop();
        })
        {
            IsBackground = true,
            Name = "Computerwelt GLES context",
        };
        thread.Start();
        HeadlessGles? result = ready.Task.GetAwaiter().GetResult();
        if (result is null) why = reason;
        return result;
    }

    static nint Proc(Egl egl, string name)
    {
        byte[] n = System.Text.Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* p = n) return egl.GetProcAddress(p);
    }

    static string Str(byte* p) => p == null ? "" : Marshal.PtrToStringUTF8((nint)p) ?? "";

    /// <summary>
    /// Uses of each EGL display: the surfaceless display is one per process, shared by every
    /// context made on it, so it is terminated only when the last of them ends.
    /// </summary>
    static readonly Dictionary<nint, int> s_displays = [];

    static void Release(Egl egl, nint dpy)
    {
        lock (s_displays)
        {
            if (--s_displays[dpy] > 0) return;
            s_displays.Remove(dpy);
            egl.Terminate(dpy);
        }
    }

    void Loop()
    {
        foreach (Action a in _work.GetConsumingEnumerable()) a();
        _egl.MakeCurrent(_display, 0, 0, 0);
        _egl.DestroyContext(_display, _context);
        Release(_egl, _display);
        _work.Dispose();
        if (_egl.ReleaseThread != null) _egl.ReleaseThread();
    }

    /// <summary>Runs <paramref name="work"/> on the context's thread, where <see cref="Gl"/> is current.</summary>
    public Task<T> RunAsync<T>(Func<GL, T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryAdd(() =>
        {
            try
            {
                done.SetResult(work(Gl));
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        }))
            throw new ObjectDisposedException(nameof(HeadlessGles));
        return done.Task;
    }

    /// <summary>Ends the context and its thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _work.CompleteAdding();
        // From a work item on the context's own thread the loop ends after it returns (and disposes
        // the queue then); from any other thread, waits for it.
        if (Thread.CurrentThread != _thread) _thread.Join();
    }

    bool TryAdd(Action work)
    {
        try
        {
            return _work.TryAdd(work);
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        {
            return false; // disposed between the check and the add
        }
    }
}
