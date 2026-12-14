// Port of js/core/display.ts: the host side of kwfb
// (drivers/video/fbdev/kwfb.c), an optional display.
//
// The kernel asks wasm_driver_fb_init() once at boot; < 0 means no display
// and no /dev/fb0. With one, the guest's framebuffer memory exists only while
// some program has /dev/fb0 open. At the first open the kernel asks
// wasm_driver_fb_mode() for the size wanted (read then), fits it to its
// limits (64..4096 per side, at most 1M pixels) and calls
// wasm_driver_fb_attach() with the address of the pixels in its memory (one
// linear range of stride * height bytes) and the mode it chose. It calls it
// again on every change: a program setting another size
// (FBIOPUT_VSCREENINFO), and with 0 when the last user closes the device.
// There is no flush or vsync; a frame read while a program is mid-draw is torn.
//
// Threads. Upstream reads the pixels on the kernel's event loop, while the
// kernel is suspended. Here the kernel runs on its own threads and the host
// reads the pixels from any thread, while it runs: the guest's memory is a
// managed array that never moves or shrinks, so a read is always in bounds,
// and at worst it sees a frame half drawn (torn), which upstream's can too.
//
// Another source may take the display over (SetScanout): the virtio-gpu
// scanout (VirtioGpu.cs), while a KMS client has a framebuffer on it. The
// display then shows that picture (Mode, ReadFrame, ReadRgba), and kwfb's
// again when the scanout goes; both devices stay registered. The size wanted
// (WantedSize) is the same for both. A virtio-gpu without the display option
// gets a display whose kwfb is off (no /dev/fb0), as upstream's DisplayHost
// is there, disabled, without the option.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel.Devices;

/// <summary>A display's pixel format: a DRM fourcc (display.ts FOURCC_*).</summary>
public static class DisplayFormats
{
    /// <summary>XRGB8888 ("XR24"): 32-bit pixels, little endian B, G, R, X.</summary>
    public const uint Xrgb8888 = 0x34325258;

    /// <summary>ARGB8888 ("AR24"): as XRGB8888, with straight alpha in the high byte (kwfb.alpha=1).</summary>
    public const uint Argb8888 = 0x34325241;
}

/// <summary>The mode kwfb chose: <see cref="Height"/> rows of <see cref="Stride"/> bytes in <see cref="Format"/>.</summary>
/// <param name="Width">Pixels a row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Stride">Bytes a row.</param>
/// <param name="Format">A <see cref="DisplayFormats"/> fourcc.</param>
public readonly record struct DisplayMode(int Width, int Height, int Stride, uint Format);

/// <summary>A display size in pixels (display.ts DisplaySize).</summary>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Dpi">
/// Pixels per inch of this size on the host's screen; with it the guest learns the physical
/// size of its picture (fb_var_screeninfo width and height, in mm). 0: unknown.
/// </param>
public readonly record struct DisplaySize(int Width, int Height, double Dpi = 0);

/// <summary>The display option (<see cref="KernelOptions.Display"/>): the size wanted, and who hears of mode changes.</summary>
public sealed record DisplayOptions
{
    /// <summary>The size offered when a program first opens /dev/fb0 (the kernel fits it). Default 640x480.</summary>
    public DisplaySize Size { get; init; } = Display.DefaultSize;

    /// <summary>Asked for the size each time a program first opens /dev/fb0, instead of <see cref="Size"/>.</summary>
    public Func<DisplaySize>? SizeProvider { get; init; }

    /// <summary>
    /// A program opened the display (its mode), changed its mode, or the last one closed it (null).
    /// Called on the kernel's thread: return at once.
    /// </summary>
    public Action<DisplayMode?>? OnChange { get; init; }
}

/// <summary>Counters of the display (display.ts DisplayStats).</summary>
public sealed class DisplayStats
{
    /// <summary>wasm_driver_fb_attach() calls with pixels.</summary>
    public long Attaches;
    /// <summary>... and without (the last close).</summary>
    public long Detaches;
}

/// <summary>
/// A copy of the guest's framebuffer: <see cref="Mode"/>.Height rows of <see cref="Mode"/>.Stride
/// bytes in <see cref="Mode"/>.Format, as the guest drew them.
/// </summary>
public sealed class DisplayFrame
{
    internal DisplayFrame(DisplayMode mode, byte[] pixels)
    {
        Mode = mode;
        Pixels = pixels;
    }

    /// <summary>The mode the frame is in.</summary>
    public DisplayMode Mode { get; }

    /// <summary>Pixels across.</summary>
    public int Width => Mode.Width;

    /// <summary>Rows.</summary>
    public int Height => Mode.Height;

    /// <summary>Bytes a row of <see cref="Pixels"/>.</summary>
    public int Stride => Mode.Stride;

    /// <summary>The pixels, XRGB8888 or ARGB8888 (<see cref="Mode"/>.Format): little endian B, G, R, X/A.</summary>
    public byte[] Pixels { get; }

    /// <summary>The pixel at (<paramref name="x"/>, <paramref name="y"/>) as 0xAARRGGBB (alpha 0xff for XRGB).</summary>
    public uint this[int x, int y]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)x, (uint)Width, nameof(x));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(Pixels.AsSpan(y * Stride + x * 4, 4));
            return Mode.Format == DisplayFormats.Argb8888 ? p : p | 0xff000000;
        }
    }

    /// <summary>The frame as straight RGBA, <see cref="Width"/> * 4 bytes a row (opaque for XRGB).</summary>
    public byte[] ToRgba()
    {
        var rgba = new byte[Width * Height * 4];
        Display.XrgbToRgba(Pixels, Mode, rgba);
        return rgba;
    }

    /// <summary>The frame as a binary PPM (P6) image (display.ts frameToPpm).</summary>
    public byte[] ToPpm() => Display.FrameToPpm(ToRgba(), Width, Height);
}

/// <summary>
/// The host side of kwfb: where the guest's pixels are, if anywhere (display.ts DisplayHost).
/// <see cref="Kernel.Display"/>; null without <see cref="KernelOptions.Display"/>.
/// </summary>
public sealed class Display
{
    /// <summary>The size offered without one (640x480).</summary>
    public static readonly DisplaySize DefaultSize = new(640, 480);


    /// <summary>kwfb's framebuffer while attached: where, and in what mode.</summary>
    sealed record Attachment(long Address, DisplayMode Mode);

    readonly Kernel _k;
    readonly DisplayOptions _options;
    Func<DisplaySize>? _sizeProvider;
    DisplaySize _size;
    DisplaySize? _offered;
    volatile Attachment? _fb;
    volatile ScanoutSource? _source;
    long _changes;

    internal Display(Kernel k, DisplayOptions options, bool framebuffer = true)
    {
        _k = k;
        _options = options;
        FramebufferEnabled = framebuffer;
        _size = options.Size;
        _sizeProvider = options.SizeProvider;
    }

    /// <summary>Whether the guest has kwfb (/dev/fb0): false for the display a virtio-gpu brings alone.</summary>
    public bool FramebufferEnabled { get; }

    /// <summary>Did the kernel ask (wasm_driver_fb_init)? False for a kernel without kwfb.</summary>
    public bool Probed { get; private set; }

    /// <summary>Counters.</summary>
    public DisplayStats Stats { get; } = new();

    /// <summary>The mode of what the display shows: the virtio-gpu scanout's, else kwfb's while some program has /dev/fb0 open, else null.</summary>
    public DisplayMode? Mode => _source?.Mode ?? _fb?.Mode;

    /// <summary>Whether the virtio-gpu scanout has the display (a KMS client set a framebuffer on it).</summary>
    public bool ScanoutActive => _source is not null;

    /// <summary>Lets another source have the display (virtio-gpu's scanout), or gives it back to kwfb (null).</summary>
    internal void SetScanout(ScanoutSource? source, Action<Action>? defer = null)
    {
        if (source is null && _source is null) return;
        _source = source;
        if (source is not null) Interlocked.Increment(ref Stats.Attaches);
        else Interlocked.Increment(ref Stats.Detaches);
        // The device sets its scanout under its lock: the handlers run once it is released
        // (a handler that waited for another thread taking that lock would deadlock the device).
        if (defer is not null) defer(Notify);
        else Notify();
    }

    /// <summary>Counts mode changes (attaches and detaches): a frame reader learns of one without the event.</summary>
    public long ModeChanges => Interlocked.Read(ref _changes);

    /// <summary>
    /// A program opened the display (its mode), changed its mode, or the last one closed it
    /// (null). Raised on the kernel's thread: handlers must return at once.
    /// </summary>
    public event Action<DisplayMode?>? ModeChanged;

    /// <summary>The size the host wants now (the option, or its provider's answer; default 640x480).</summary>
    public DisplaySize WantedSize()
    {
        DisplaySize s = _size;
        if (_sizeProvider is { } f)
        {
            try
            {
                s = f();
            }
            catch (Exception e)
            {
                _k.Log($"[display] size callback failed: {e.Message}");
                s = DefaultSize;
            }
        }
        return s;
    }

    /// <summary>
    /// Replaces the size wanted from now on. A program that has /dev/fb0 open keeps its mode
    /// (scale the picture): the size is asked at the next first open. A virtio-gpu tells its
    /// driver at once (a hotplug: <see cref="VirtioGpu.DisplayChanged"/>; instance.ts updateDisplaySize).
    /// </summary>
    public void SetSize(DisplaySize size)
    {
        _size = size;
        _sizeProvider = null;
        if (_k.Result is null) _k.Gpu?.DisplayChanged();
    }

    /// <summary>Replaces the size wanted with a provider asked at each first open (and by a virtio-gpu, which is told now).</summary>
    public void SetSize(Func<DisplaySize> provider)
    {
        _sizeProvider = provider ?? throw new ArgumentNullException(nameof(provider));
        if (_k.Result is null) _k.Gpu?.DisplayChanged();
    }

    /// <summary>The size in mm at which the host shows <paramref name="mode"/>: fitted into the offered area, aspect kept.</summary>
    int Physical(DisplayMode mode)
    {
        if (_offered is not { } o || !(o.Dpi > 0) || mode.Width == 0 || mode.Height == 0) return 0;
        double scale = Math.Min((double)o.Width / mode.Width, (double)o.Height / mode.Height);
        int Mm(int px) => (int)Math.Min(0xffff, Math.Max(1, Math.Round(px * scale * 25.4 / o.Dpi, MidpointRounding.AwayFromZero)));
        return (Mm(mode.Width) << 16) | Mm(mode.Height);
    }

    static long Ptr(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    internal void Register(HostImports imports)
    {
        // Without kwfb its probe answers -ENODEV (HostImports): no /dev/fb0.
        if (!FramebufferEnabled) return;
        imports.Add("unkernel", "wasm_driver_fb_init", (_, r) =>
        {
            Probed = true;
            r[0] = new Value(0L);
        });
        // The size wanted at first open: width << 16 | height (the kernel fits it).
        imports.Add("unkernel", "wasm_driver_fb_mode", (_, r) =>
        {
            DisplaySize s = WantedSize();
            _offered = s;
            int w = Math.Min(0xffff, Math.Max(1, s.Width > 0 ? s.Width : DefaultSize.Width));
            int h = Math.Min(0xffff, Math.Max(1, s.Height > 0 ? s.Height : DefaultSize.Height));
            r[0] = new Value((w << 16) | h);
        });
        // Returns the picture's physical size, width_mm << 16 | height_mm (0: unknown).
        imports.Add("unkernel", "wasm_driver_fb_attach", (a, r) => r[0] = new Value(Attach(Ptr(a[0]), (uint)a[1].Data.Int32, (uint)a[2].Data.Int32, (uint)a[3].Data.Int32, (uint)a[4].Data.Int32)));
    }

    /// <summary>
    /// Copies the framebuffer out of guest memory, holding a use of its mapping while it does:
    /// these are called from host threads, which may read after the kernel exited and unmapped
    /// it (an access violation ends the process). False once the memory is gone.
    /// </summary>
    bool CopyGuest(long address, Span<byte> destination)
    {
        if (_k.Result is not null) return false;
        Wacs.Core.Runtime.Types.MappedMemory? map = _k.Memory.Instance.Mapping;
        if (map is not null && !map.AddUser()) return false;
        try
        {
            if (_k.Result is not null) return false;
            _k.Memory.Span(address, destination.Length).CopyTo(destination);
            return true;
        }
        finally
        {
            map?.RemoveUser();
        }
    }

    int Attach(long addr, uint width, uint height, uint stride, uint format)
    {
        if (addr != 0)
        {
            if ((format != DisplayFormats.Xrgb8888 && format != DisplayFormats.Argb8888) || width > 0xffff || height > 0xffff
                || stride < (ulong)width * 4 || stride > int.MaxValue || addr < 0 || addr % 4 != 0
                || (long)stride * height > Array.MaxLength || addr > _k.Memory.Length - (long)stride * height)
            {
                _k.Log($"[display] unusable framebuffer at 0x{addr:x}: {width}x{height}, stride {stride}, format 0x{format:x}");
                return 0;
            }
            var mode = new DisplayMode((int)width, (int)height, (int)stride, format);
            _fb = new Attachment(addr, mode);
            Interlocked.Increment(ref Stats.Attaches);
        }
        else
        {
            _fb = null;
            Interlocked.Increment(ref Stats.Detaches);
        }
        // While a scanout has the display, kwfb changes nothing that is shown.
        if (_source is null) Notify();
        return _fb is { } fb ? Physical(fb.Mode) : 0;
    }

    void Notify()
    {
        Interlocked.Increment(ref _changes);
        DisplayMode? mode = Mode;
        try
        {
            _options.OnChange?.Invoke(mode);
            ModeChanged?.Invoke(mode);
        }
        catch (Exception e)
        {
            _k.Log($"[display] a mode change handler failed: {e.Message}");
        }
    }

    /// <summary>The state a snapshot keeps (display.ts DisplaySnapshot: the pixels are in the kernel's memory).</summary>
    internal JsonObject? SaveState()
    {
        if (!Probed) return null;
        Attachment? fb = _fb;
        var o = new JsonObject { ["addr"] = fb?.Address ?? 0 };
        o["mode"] = fb is null ? null : new JsonObject
        {
            ["width"] = fb.Mode.Width,
            ["height"] = fb.Mode.Height,
            ["stride"] = fb.Mode.Stride,
            ["format"] = fb.Mode.Format,
        };
        if (_offered is { } s)
        {
            var off = new JsonObject { ["width"] = s.Width, ["height"] = s.Height };
            if (s.Dpi > 0) off["dpi"] = s.Dpi;
            o["offered"] = off;
        }
        else o["offered"] = null;
        return o;
    }

    /// <summary>
    /// A restored snapshot: the kernel does not ask init or attach again, so take the saved
    /// attachment and tell the listeners, as an attach would.
    /// </summary>
    internal void RestoreState(JsonObject s)
    {
        Probed = true;
        _offered = s["offered"] is JsonObject o
            ? new DisplaySize(DeviceJson.Int(o["width"]), DeviceJson.Int(o["height"]), DeviceJson.Double(o["dpi"]))
            : null;
        long addr = DeviceJson.Long(s["addr"]);
        if (s["mode"] is JsonObject m && addr != 0)
        {
            var mode = new DisplayMode(DeviceJson.Int(m["width"]), DeviceJson.Int(m["height"]), DeviceJson.Int(m["stride"]), (uint)DeviceJson.Long(m["format"]));
            if (mode.Width > 0 && mode.Height > 0 && mode.Stride >= mode.Width * 4L && (long)mode.Stride * mode.Height <= Array.MaxLength && addr + (long)mode.Stride * mode.Height <= _k.Memory.Length)
            {
                _fb = new Attachment(addr, mode);
                Notify();
                return;
            }
        }
        _fb = null;
    }

    /// <summary>
    /// A copy of the current frame in the guest's format (XRGB8888 or ARGB8888, with its
    /// stride), or null while no program has /dev/fb0 open. Callable from any thread; a frame
    /// copied while a program draws is torn, as upstream's.
    /// </summary>
    public DisplayFrame? ReadFrame()
    {
        if (_source is { } src)
        {
            var px = new byte[checked(src.Mode.Stride * src.Mode.Height)];
            return src.CopyTo(px) ? new DisplayFrame(src.Mode, px) : null;
        }
        Attachment? fb = _fb;
        if (fb is null) return null;
        var pixels = new byte[checked(fb.Mode.Stride * fb.Mode.Height)];
        return CopyGuest(fb.Address, pixels) ? new DisplayFrame(fb.Mode, pixels) : null;
    }

    /// <summary>
    /// Copies the current frame into <paramref name="destination"/> (at least
    /// <see cref="DisplayMode.Stride"/> * <see cref="DisplayMode.Height"/> bytes), reusing a
    /// buffer across frames; the mode it is in, or null while detached (or when the buffer is short).
    /// </summary>
    public DisplayMode? ReadFrame(Span<byte> destination)
    {
        if (_source is { } src)
            return destination.Length >= (long)src.Mode.Stride * src.Mode.Height && src.CopyTo(destination) ? src.Mode : null;
        Attachment? fb = _fb;
        if (fb is null) return null;
        int n = checked(fb.Mode.Stride * fb.Mode.Height);
        if (destination.Length < n) return null;
        return CopyGuest(fb.Address, destination[..n]) ? fb.Mode : null;
    }

    /// <summary>
    /// The current frame as straight RGBA (display.ts readRGBA), <c>width * 4</c> bytes a row,
    /// into <paramref name="rgba"/> when it has the right size, else a new array; null while detached.
    /// </summary>
    public byte[]? ReadRgba(out DisplayMode mode, byte[]? rgba = null)
    {
        mode = default;
        if (_source is { } src)
        {
            var px = new byte[checked(src.Mode.Stride * src.Mode.Height)];
            if (!src.CopyTo(px)) return null;
            mode = src.Mode;
            int size = checked(mode.Width * mode.Height * 4);
            if (rgba is null || rgba.Length != size) rgba = new byte[size];
            XrgbToRgba(px, mode, rgba);
            return rgba;
        }
        Attachment? fb = _fb;
        if (fb is null) return null;
        mode = fb.Mode;
        int n = checked(mode.Width * mode.Height * 4);
        if (rgba is null || rgba.Length != n) rgba = new byte[n];
        var raw = new byte[checked(mode.Stride * mode.Height)];
        if (!CopyGuest(fb.Address, raw)) return null;
        XrgbToRgba(raw, mode, rgba);
        return rgba;
    }

    /// <summary>
    /// Frames at most every <paramref name="interval"/> while a program has the display open
    /// (none while it is closed), until <paramref name="cancellationToken"/> or the kernel's end.
    /// Upstream's host pulls a frame per animation frame; this is that pull, on a timer.
    /// </summary>
    public async IAsyncEnumerable<DisplayFrame> FramesAsync(TimeSpan interval, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        using var timer = new PeriodicTimer(interval);
        while (_k.Result is null)
        {
            if (ReadFrame() is { } f) yield return f;
            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false)) yield break;
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Converts kwfb pixels (<paramref name="mode"/>: rows of its stride) to straight RGBA, width * 4
    /// bytes a row, opaque for XRGB (display.ts xrgbToRgba).
    /// </summary>
    public static void XrgbToRgba(ReadOnlySpan<byte> source, DisplayMode mode, Span<byte> rgba)
    {
        int width = mode.Width, height = mode.Height;
        if (rgba.Length < width * height * 4) throw new ArgumentException("the RGBA buffer is too small for the mode", nameof(rgba));
        if (source.Length < (height > 0 ? (height - 1) * mode.Stride + width * 4 : 0)) throw new ArgumentException("the pixels are fewer than the mode has", nameof(source));
        uint opaque = mode.Format == DisplayFormats.Argb8888 ? 0u : 0xff000000u;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = source.Slice(y * mode.Stride, width * 4);
            Span<byte> dst = rgba.Slice(y * width * 4, width * 4);
            // 0xAARRGGBB in, 0xAABBGGRR out (little endian).
            for (int x = 0; x < width * 4; x += 4)
            {
                uint p = BinaryPrimitives.ReadUInt32LittleEndian(row[x..]);
                BinaryPrimitives.WriteUInt32LittleEndian(dst[x..], opaque | (p & 0xff00ff00) | ((p & 0xff) << 16) | ((p >> 16) & 0xff));
            }
        }
    }

    /// <summary>RGBA pixels (<paramref name="width"/> * 4 bytes a row) as a binary PPM (P6) image (display.ts frameToPpm).</summary>
    public static byte[] FrameToPpm(ReadOnlySpan<byte> rgba, int width, int height)
    {
        byte[] header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        int n = width * height;
        if (rgba.Length < n * 4) throw new ArgumentException("fewer pixels than width * height", nameof(rgba));
        var output = new byte[header.Length + n * 3];
        header.CopyTo(output, 0);
        for (int i = 0, o = header.Length; i < n; i++, o += 3)
        {
            output[o] = rgba[i * 4];
            output[o + 1] = rgba[i * 4 + 1];
            output[o + 2] = rgba[i * 4 + 2];
        }
        return output;
    }
}
