// Port of graphics/js/virtio-gpu.ts: a virtio-gpu device model (virtio spec 5.7)
// for the guest's stock drivers/gpu/drm/virtio driver over kwvirtio
// (Virtio.cs): /dev/dri/card0 (driver name "virtio_gpu") with KMS on one
// scanout, shown on the host's display (Display.cs) instead of kwfb's pixels
// while it is set.
//
// 2D: GET_DISPLAY_INFO, GET_EDID (VIRTIO_GPU_F_EDID: the size and the
// physical size of the display, fitted by FitSize(); a change on a running
// machine is a display event, DisplayChanged()), RESOURCE_CREATE_2D,
// RESOURCE_UNREF, RESOURCE_ATTACH_BACKING and DETACH_BACKING, SET_SCANOUT,
// TRANSFER_TO_HOST_2D, RESOURCE_FLUSH, and the cursor queue (taken and
// ignored). Without a backend there are no capsets (no VIRTIO_GPU_F_VIRGL), so
// Mesa in the guest renders in software on dumb buffers.
//
// Resources: a guest resource's pixels live in its backing, guest pages the
// driver attached (scattered; kernel memory offsets, read in place). The host
// keeps a copy (XRGB8888) only of resources that have been scanned out:
// SET_SCANOUT fills it from the backing, and TRANSFER_TO_HOST_2D copies the
// transferred rectangle into it, converting the format if need be. The display
// reads that copy, so a frame is never torn, and memory goes only to resources
// that are shown. RESOURCE_FLUSH counts frames (Stats.Flushes; OnFlush).
//
// Commands are taken in order. The 2D ones answer during the notify import.
// Everything else (3D: contexts, SUBMIT_3D, RESOURCE_CREATE_3D, 3D transfers,
// capsets, blobs; and resource commands for ids the 2D model did not create)
// goes to the IGpuBackend if the host gave one, else gets ERR_UNSPEC. A
// backend may answer later (a ValueTask that is not complete): an unfenced
// command then holds the queue until it is answered; a fenced one does not,
// and fenced answers go back in the order the commands came (the driver
// signals every fence up to the one answered).
//
// Upstream's backend is virglrenderer compiled to wasm on the browser's
// WebGL2 (gl-gpu.ts). Its module needs about 165 WebGL2 entry points, which
// this host has no implementation of, so the 3D side here is only the
// interface: a host that has a renderer (a native virglrenderer, a GPU
// binding of its own) supplies it, and it is handed exactly the commands and
// the guest memory the device would read.
using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace Computerwelt.Unkernel.Devices;

/// <summary>virtio-gpu command and response types (virtio_gpu.h), for <see cref="IGpuBackend"/> implementations.</summary>
public static class VirtioGpuProtocol
{
    /// <summary>VIRTIO_ID_GPU.</summary>
    public const int DeviceId = 16;

    /// <summary>VIRTIO_GPU_F_VIRGL: 3D commands (a backend offers it).</summary>
    public const ulong FeatureVirgl = 1UL << 0;
    /// <summary>VIRTIO_GPU_F_EDID: GET_EDID (always offered).</summary>
    public const ulong FeatureEdid = 1UL << 1;
    /// <summary>VIRTIO_GPU_F_RESOURCE_UUID.</summary>
    public const ulong FeatureResourceUuid = 1UL << 2;
    /// <summary>VIRTIO_GPU_F_RESOURCE_BLOB.</summary>
    public const ulong FeatureResourceBlob = 1UL << 3;
    /// <summary>VIRTIO_GPU_F_CONTEXT_INIT.</summary>
    public const ulong FeatureContextInit = 1UL << 4;

    /// <summary>sizeof(struct virtio_gpu_ctrl_hdr).</summary>
    public const int HeaderSize = 24;
    /// <summary>VIRTIO_GPU_FLAG_FENCE.</summary>
    public const uint FlagFence = 1;
    /// <summary>VIRTIO_GPU_FLAG_INFO_RING_IDX.</summary>
    public const uint FlagInfoRingIdx = 2;

#pragma warning disable CS1591 // the names are virtio_gpu.h's
    public const uint GetDisplayInfo = 0x0100;
    public const uint ResourceCreate2d = 0x0101;
    public const uint ResourceUnref = 0x0102;
    public const uint SetScanout = 0x0103;
    public const uint ResourceFlush = 0x0104;
    public const uint TransferToHost2d = 0x0105;
    public const uint ResourceAttachBacking = 0x0106;
    public const uint ResourceDetachBacking = 0x0107;
    public const uint GetCapsetInfo = 0x0108;
    public const uint GetCapset = 0x0109;
    public const uint GetEdid = 0x010a;
    public const uint ResourceAssignUuid = 0x010b;
    public const uint ResourceCreateBlob = 0x010c;
    public const uint SetScanoutBlob = 0x010d;
    public const uint CtxCreate = 0x0200;
    public const uint CtxDestroy = 0x0201;
    public const uint CtxAttachResource = 0x0202;
    public const uint CtxDetachResource = 0x0203;
    public const uint ResourceCreate3d = 0x0204;
    public const uint TransferToHost3d = 0x0205;
    public const uint TransferFromHost3d = 0x0206;
    public const uint Submit3d = 0x0207;
    public const uint ResourceMapBlob = 0x0208;
    public const uint ResourceUnmapBlob = 0x0209;
    public const uint UpdateCursor = 0x0300;
    public const uint MoveCursor = 0x0301;

    public const uint OkNoData = 0x1100;
    public const uint OkDisplayInfo = 0x1101;
    public const uint OkCapsetInfo = 0x1102;
    public const uint OkCapset = 0x1103;
    public const uint OkEdid = 0x1104;
    public const uint OkResourceUuid = 0x1105;
    public const uint OkMapInfo = 0x1106;
    public const uint ErrUnspec = 0x1200;
    public const uint ErrOutOfMemory = 0x1201;
    public const uint ErrInvalidScanoutId = 0x1202;
    public const uint ErrInvalidResourceId = 0x1203;
    public const uint ErrInvalidContextId = 0x1204;
    public const uint ErrInvalidParameter = 0x1205;
#pragma warning restore CS1591

    /// <summary>A response of <paramref name="size"/> bytes with only the type set.</summary>
    public static byte[] Response(uint type, int size = HeaderSize)
    {
        var b = new byte[Math.Max(size, HeaderSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(b, type);
        return b;
    }
}

/// <summary>A rectangle of a resource (struct virtio_gpu_rect).</summary>
public readonly record struct GpuRect(int X, int Y, int Width, int Height);

/// <summary>The size of a resource a backend created (SET_SCANOUT of it).</summary>
public readonly record struct GpuResourceSize(int Width, int Height);

/// <summary>
/// The guest memory a backend may read and write for a command: the backing pages of a resource
/// the 2D model created, and guest addresses the command names. Every access is checked against
/// the kernel's memory, and fails once the kernel has exited.
/// </summary>
public sealed class GpuBackendContext
{
    readonly Kernel? _kernel;
    readonly GuestMemory _memory;
    readonly Func<uint, IReadOnlyList<VirtqBuffer>?> _backing;

    internal GpuBackendContext(Kernel? kernel, GuestMemory memory, Func<uint, IReadOnlyList<VirtqBuffer>?> backing)
    {
        _kernel = kernel;
        _memory = memory;
        _backing = backing;
    }

    /// <summary>The kernel's memory size: every guest address is below it.</summary>
    public long MemoryLength => _memory.Length;

    /// <summary>The backing pages of a resource the 2D model created, or null.</summary>
    public IReadOnlyList<VirtqBuffer>? Backing(uint resourceId) => _backing(resourceId);

    /// <summary>Copies guest memory at <paramref name="address"/> into <paramref name="destination"/>.</summary>
    public void Read(long address, Span<byte> destination)
    {
        Wacs.Core.Runtime.Types.MappedMemory? map = Enter();
        try
        {
            _memory.Span(address, destination.Length).CopyTo(destination);
        }
        finally
        {
            map?.RemoveUser();
        }
    }

    /// <summary>Copies <paramref name="source"/> into guest memory at <paramref name="address"/>.</summary>
    public void Write(long address, ReadOnlySpan<byte> source)
    {
        Wacs.Core.Runtime.Types.MappedMemory? map = Enter();
        try
        {
            source.CopyTo(_memory.Span(address, source.Length));
        }
        finally
        {
            map?.RemoveUser();
        }
    }

    /// <summary>Holds a use of the mapped memory (it is unmapped at the kernel's exit), or throws once it is gone.</summary>
    Wacs.Core.Runtime.Types.MappedMemory? Enter()
    {
        if (_kernel?.Result is not null) throw new ObjectDisposedException("kernel", "the kernel has exited");
        Wacs.Core.Runtime.Types.MappedMemory? map = _memory.Instance.Mapping;
        if (map is not null && !map.AddUser()) throw new ObjectDisposedException("kernel", "the kernel has exited");
        return map;
    }
}

/// <summary>
/// The 3D side of the virtio-gpu device (virtio-gpu.ts GpuBackend): a renderer such as
/// virglrenderer. The device hands it every command the 2D model does not handle
/// (GET_CAPSET_INFO and GET_CAPSET included), as a copy, header first, and writes back what it
/// answers (header first; the device fills in the fence fields of the request). Null answers
/// ERR_UNSPEC. A ValueTask that is not complete answers later: an unfenced command holds the
/// queue until then, fenced answers go back in the order the commands came. Calls are made on
/// the kernel's thread, one at a time; return at once and finish the work elsewhere.
/// </summary>
public interface IGpuBackend
{
    /// <summary>Feature bits added to the device's (<see cref="VirtioGpuProtocol.FeatureVirgl"/>, ...).</summary>
    ulong Features { get; }

    /// <summary>num_capsets in the config space, read when the driver probes; the capsets themselves come through <see cref="CommandAsync"/>.</summary>
    int CapsetCount { get; }

    /// <summary>A command (header first; the request's bytes, a copy) and the guest memory it may touch.</summary>
    ValueTask<byte[]?> CommandAsync(ReadOnlyMemory<byte> command, GpuBackendContext context);

    /// <summary>The size of a resource the backend created (SET_SCANOUT of it), or null.</summary>
    GpuResourceSize? Resource(uint resourceId);

    /// <summary>The driver reset the device: forget every context and resource.</summary>
    void Reset() { }

    /// <summary>Why a snapshot cannot be taken now (state only the renderer holds, e.g. "virtio-gpu contexts"), or "".</summary>
    string Blocker() => "";

    /// <summary>
    /// The picture of a backend resource on the scanout, as XRGB8888 rows of
    /// <paramref name="stride"/> bytes for <paramref name="rect"/>; false when it has none
    /// (<see cref="Display.ReadFrame()"/> then gives null, as upstream's display has no pixels
    /// for a GL texture).
    /// </summary>
    bool ReadScanout(uint resourceId, GpuRect rect, Span<byte> xrgb, int stride) => false;
}

/// <summary>The virtio-gpu option (<see cref="KernelOptions.Gpu"/>).</summary>
public sealed record GpuOptions
{
    /// <summary>The 3D side; null (the default) is the 2D device.</summary>
    public IGpuBackend? Backend { get; init; }

    /// <summary>A RESOURCE_FLUSH of the scanout's resource (the rectangle). Called on the kernel's thread: return at once.</summary>
    public Action<GpuRect>? OnFlush { get; init; }
}

/// <summary>Counters of the virtio-gpu device (virtio-gpu.ts VirtioGpuStats).</summary>
public sealed class VirtioGpuStats
{
    /// <summary>Commands taken from the control queue.</summary>
    public long Commands;
    /// <summary>Commands answered with an error.</summary>
    public long Errors;
    /// <summary>TRANSFER_TO_HOST_2D commands.</summary>
    public long Transfers;
    /// <summary>Bytes TRANSFER_TO_HOST_2D copied into host copies.</summary>
    public long TransferBytes;
    /// <summary>RESOURCE_FLUSH of the scanout's resource: frames.</summary>
    public long Flushes;
    /// <summary>Cursor commands (taken and ignored).</summary>
    public long Cursor;
    /// <summary>Commands handed to the backend.</summary>
    public long Backend;
}

/// <summary>A picture that takes the display over from kwfb (display.ts DisplaySource).</summary>
internal abstract class ScanoutSource(DisplayMode mode)
{
    public DisplayMode Mode { get; } = mode;

    /// <summary>Copies the picture (Mode.Height rows of Mode.Stride bytes) into <paramref name="destination"/>; false when it has no pixels here.</summary>
    public abstract bool CopyTo(Span<byte> destination);
}

/// <summary>
/// The guest's virtio-gpu device (<see cref="Kernel.Gpu"/>): /dev/dri/card0 with KMS on one
/// scanout, which <see cref="Kernel.Display"/> shows while a KMS client has a framebuffer on it.
/// </summary>
public sealed class VirtioGpu : IVirtioDeviceModel
{
    const int Hdr = VirtioGpuProtocol.HeaderSize;
    const int MaxScanouts = 16;
    const int EventDisplay = 1;

    /// <summary>virtio_gpu_formats with 4 bytes per pixel: the byte offsets of B, G and R in a pixel.</summary>
    internal static readonly Dictionary<uint, (int B, int G, int R)> Formats = new()
    {
        [1] = (0, 1, 2), // B8G8R8A8_UNORM
        [2] = (0, 1, 2), // B8G8R8X8_UNORM
        [3] = (3, 2, 1), // A8R8G8B8_UNORM
        [4] = (3, 2, 1), // X8R8G8B8_UNORM
        [67] = (2, 1, 0), // R8G8B8A8_UNORM
        [68] = (1, 2, 3), // X8B8G8R8_UNORM
        [121] = (1, 2, 3), // A8B8G8R8_UNORM
        [134] = (2, 1, 0), // R8G8B8X8_UNORM
    };

    sealed class Resource(uint id, uint format, int width, int height)
    {
        public readonly uint Id = id;
        public readonly uint Format = format;
        public readonly int Width = width;
        public readonly int Height = height;
        public VirtqBuffer[]? Backing;
        public long[] Starts = [];
        /// <summary>XRGB8888 copy, Width * 4 bytes a row; made when it is first scanned out.</summary>
        public byte[]? Host;
    }

    sealed class GpuError(uint code, string message) : Exception(message)
    {
        public uint Code { get; } = code;
    }

    readonly Kernel? _kernel;
    readonly Func<GuestMemory> _memory;
    readonly VirtioHost _host;
    readonly Display _display;
    readonly IGpuBackend? _backend;
    readonly Action<GpuRect>? _onFlush;
    readonly Action<string> _log;
    readonly Dictionary<uint, Resource> _resources = [];
    (Resource Res, GpuRect Rect)? _scanout;
    (uint Id, GpuRect Rect)? _scanout3d;
    int _eventsRead;
    DisplaySize? _told;
    bool _stalled;
    Task? _fenceTail;
    int _pending;
    int _epoch;

    internal VirtioGpu(Kernel? kernel, Func<GuestMemory> memory, VirtioHost host, Display display, GpuOptions options, Action<string> log)
    {
        _kernel = kernel;
        _memory = memory;
        _host = host;
        _display = display;
        _backend = options.Backend;
        _onFlush = options.OnFlush;
        _log = log;
    }

    /// <summary>Counters.</summary>
    public VirtioGpuStats Stats { get; } = new();

    /// <summary>The 3D side the host gave, or null (the 2D device).</summary>
    public IGpuBackend? Backend => _backend;

    int IVirtioDeviceModel.DeviceId => VirtioGpuProtocol.DeviceId;

    /// <summary>controlq, cursorq.</summary>
    IReadOnlyList<int> IVirtioDeviceModel.QueueSizes { get; } = [256, 16];

    ulong IVirtioDeviceModel.Features() => VirtioGpuProtocol.FeatureEdid | (_backend?.Features ?? 0);

    byte[] IVirtioDeviceModel.Config()
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)_eventsRead);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 0); // events_clear
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 1); // num_scanouts
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), (uint)(_backend?.CapsetCount ?? 0));
        return b;
    }

    void IVirtioDeviceModel.ConfigWrite(int offset, ReadOnlySpan<byte> data)
    {
        // events_clear (offset 4): write 1 to clear.
        if (offset == 4 && data.Length >= 4) _eventsRead &= ~(int)BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    void IVirtioDeviceModel.SetFeatures(ulong features) { }

    void IVirtioDeviceModel.Ready(IReadOnlyList<Virtqueue?> queues) { }

    /// <summary>
    /// The host's display size may have changed (<see cref="Display.SetSize(DisplaySize)"/>): when
    /// it differs from the size the driver last read, set VIRTIO_GPU_EVENT_DISPLAY and raise a
    /// config interrupt. The driver then asks for the EDID and the display info again and sends a
    /// hotplug uevent; a KMS client that probes the connector finds the new preferred mode. Before
    /// the driver has read a size nothing is raised; <paramref name="force"/> raises it anyway.
    /// True when raised.
    /// </summary>
    public bool DisplayChanged(bool force = false)
    {
        lock (_host.Gate)
        {
            DisplaySize s = Size();
            if (!force && (_told is not { } t || (t.Width == s.Width && t.Height == s.Height && t.Dpi == s.Dpi))) return false;
            _eventsRead |= EventDisplay;
        }
        _host.ConfigChanged(this);
        return true;
    }

    /// <summary>The display size the driver last read (GET_DISPLAY_INFO), or null before it has.</summary>
    public DisplaySize? DisplaySize
    {
        get
        {
            lock (_host.Gate) return _told;
        }
    }

    /// <summary>Resources the 2D model holds.</summary>
    public int ResourceCount
    {
        get
        {
            lock (_host.Gate) return _resources.Count;
        }
    }

    /// <summary>The scanout's mode, or null while nothing is scanned out.</summary>
    public DisplayMode? ScanoutMode
    {
        get
        {
            lock (_host.Gate)
            {
                if (_scanout3d is { } t) return new DisplayMode(t.Rect.Width, t.Rect.Height, t.Rect.Width * 4, DisplayFormats.Xrgb8888);
                if (_scanout is { } s) return new DisplayMode(s.Rect.Width, s.Rect.Height, s.Res.Width * 4, DisplayFormats.Xrgb8888);
                return null;
            }
        }
    }

    void IVirtioDeviceModel.Reset()
    {
        _epoch++;
        _resources.Clear();
        SetScanout(null);
        _hostBytes = 0;
        _scanout3d = null;
        _eventsRead = 0;
        _stalled = false;
        _fenceTail = null;
        _pending = 0;
        try
        {
            _backend?.Reset();
        }
        catch (Exception e)
        {
            _log($"[virtio-gpu] backend reset: {e.Message}");
        }
    }

    string IVirtioDeviceModel.Blocker() => string.Join(", ", new[] { _pending > 0 ? "virtio-gpu commands" : "", Held() }.Where(s => s.Length > 0));

    string IVirtioDeviceModel.Held() => Held();

    /// <summary>
    /// State only the host holds and a snapshot cannot save, which lasts while the program that
    /// made it runs ("virtio-gpu resources", or the backend's), or "".
    /// </summary>
    string Held()
    {
        string back = "";
        try
        {
            back = _backend?.Blocker() ?? "";
        }
        catch (Exception e)
        {
            back = "virtio-gpu backend (" + e.Message + ")";
        }
        return _resources.Count > 0 && !back.Contains("virtio-gpu resources", StringComparison.Ordinal)
            ? string.Join(", ", new[] { "virtio-gpu resources", back }.Where(s => s.Length > 0))
            : back;
    }

    void IVirtioDeviceModel.Notify(Virtqueue q)
    {
        if (q.Index == 1)
        {
            // Cursor commands: no answer but the buffer back.
            for (VirtqChain? c = q.Pop(); c is not null; c = q.Pop())
            {
                Stats.Cursor++;
                q.Push(c, 0);
            }
            return;
        }
        Drain(q);
    }

    /// <summary>
    /// The longest command the device reads (ATTACH_BACKING of 65536 entries, a 3D command buffer):
    /// a chain's readable part is whatever the guest describes, up to 256 times its memory, and was
    /// copied whole before the command was looked at.
    /// </summary>
    const int MaxCommandBytes = 1 << 20;

    /// <summary>The most 2D resources a guest holds at once (each is a host object until UNREF).</summary>
    const int MaxResources = 4096;

    /// <summary>
    /// The most host memory the scanned-out resources' copies take (a 16384 x 16384 resource's is
    /// 1 GiB, and the guest chooses the size): past it SET_SCANOUT answers ERR_OUT_OF_MEMORY.
    /// </summary>
    const long MaxHostBytes = 256L << 20;

    /// <summary>The bytes of the resources' host copies (<see cref="Resource.Host"/>).</summary>
    long _hostBytes;

    void FreeHost(Resource res)
    {
        if (res.Host is null) return;
        _hostBytes -= res.Host.Length;
        res.Host = null;
    }

    void Drain(Virtqueue q)
    {
        while (!_stalled)
        {
            VirtqChain? chain = q.Pop();
            if (chain is null) return;
            // Past the limit only the header is read, for the answer (its fence and context).
            bool tooLong = chain.ReadableLength > MaxCommandBytes;
            byte[] req = q.Read(chain, tooLong ? Hdr : MaxCommandBytes);
            Stats.Commands++;
            ValueTask<byte[]?> res;
            try
            {
                if (tooLong) throw new GpuError(VirtioGpuProtocol.ErrOutOfMemory, $"a command of {chain.ReadableLength} bytes");
                res = Command(req);
            }
            catch (Exception e) when (e is not VirtioException)
            {
                res = new ValueTask<byte[]?>(Error(e));
            }
            bool fenced = req.Length >= Hdr && (BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4)) & VirtioGpuProtocol.FlagFence) != 0;
            if (res.IsCompleted)
            {
                byte[]? r;
                try
                {
                    r = res.Result;
                }
                catch (Exception e)
                {
                    r = Error(e);
                }
                if (fenced && _fenceTail is not null) Later(q, chain, req, Task.FromResult(r), true);
                else Answer(q, chain, req, r);
                continue;
            }
            Later(q, chain, req, res.AsTask(), fenced);
        }
    }

    /// <summary>An answer that comes later: fenced ones in order, an unfenced one holds the queue.</summary>
    void Later(Virtqueue q, VirtqChain chain, byte[] req, Task<byte[]?> res, bool fenced)
    {
        int epoch = _epoch;
        _pending++;
        // Never faults: an exception becomes an error answer (made under the lock, where the stats are).
        Task<(byte[]? R, Exception? E)> safe = res.ContinueWith(t => t.IsCompletedSuccessfully ? (t.Result, null) : ((byte[]?)null, (Exception?)(t.Exception?.InnerException ?? new OperationCanceledException())),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        void Done((byte[]? R, Exception? E) r)
        {
            if (epoch != _epoch) return;
            _pending--;
            Answer(q, chain, req, r.E is null ? r.R : Error(r.E));
        }
        if (fenced)
        {
            Task tail = null!;
            tail = (_fenceTail ?? Task.CompletedTask)
                .ContinueWith(_ => safe, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap()
                .ContinueWith(t => _host.Later(() =>
                {
                    Guard(q, () => Done(t.Result));
                    if (_fenceTail == tail) _fenceTail = null;
                }), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _fenceTail = tail;
            return;
        }
        _stalled = true;
        _ = safe.ContinueWith(t => _host.Later(() =>
        {
            if (epoch != _epoch) return;
            Guard(q, () =>
            {
                Done(t.Result);
                _stalled = false;
                Drain(q);
            });
        }), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Runs a late step on a queue; a malformed ring breaks the device as the notify import would.</summary>
    void Guard(Virtqueue q, Action step)
    {
        try
        {
            step();
        }
        catch (Exception e) when (e is VirtioException or ArgumentOutOfRangeException)
        {
            _host.Fail(q, e);
        }
    }

    byte[] Error(Exception e)
    {
        uint code = e is GpuError g ? g.Code : VirtioGpuProtocol.ErrUnspec;
        Stats.Errors++;
        if (e is not GpuError) _log($"[virtio-gpu] {e.Message}");
        return VirtioGpuProtocol.Response(code);
    }

    /// <summary>Writes the answer (header fields from the request) and returns the chain.</summary>
    static void Answer(Virtqueue q, VirtqChain chain, byte[] req, byte[]? res)
    {
        byte[] output = res ?? VirtioGpuProtocol.Response(VirtioGpuProtocol.ErrUnspec);
        if (output.Length >= Hdr && req.Length >= Hdr)
        {
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4));
            if ((flags & VirtioGpuProtocol.FlagFence) != 0)
            {
                uint o = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4));
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4), o | (flags & (VirtioGpuProtocol.FlagFence | VirtioGpuProtocol.FlagInfoRingIdx)));
                req.AsSpan(8, 8).CopyTo(output.AsSpan(8)); // fence_id
                req.AsSpan(16, 4).CopyTo(output.AsSpan(16)); // ctx_id
                output[20] = req[20]; // ring_idx
            }
        }
        q.Push(chain, q.Write(chain, output));
    }

    ValueTask<byte[]?> Command(byte[] req)
    {
        if (req.Length < Hdr) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "short command");
        uint type = BinaryPrimitives.ReadUInt32LittleEndian(req);
        void Need(int n)
        {
            if (req.Length < n) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, $"command 0x{type:x}: {req.Length} bytes");
        }
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(at));
        GpuRect Rect(int at) => new((int)Math.Min(U32(at), int.MaxValue), (int)Math.Min(U32(at + 4), int.MaxValue), (int)Math.Min(U32(at + 8), int.MaxValue), (int)Math.Min(U32(at + 12), int.MaxValue));
        static bool Outside(GpuRect r, int width, int height) => (long)r.X + r.Width > width || (long)r.Y + r.Height > height;
        static ValueTask<byte[]?> Ok(byte[] b) => new(b);
        switch (type)
        {
            case VirtioGpuProtocol.GetDisplayInfo:
                return Ok(DisplayInfo());
            case VirtioGpuProtocol.GetEdid:
            {
                Need(Hdr + 8);
                if (U32(Hdr) != 0) throw new GpuError(VirtioGpuProtocol.ErrInvalidScanoutId, "edid");
                byte[] output = VirtioGpuProtocol.Response(VirtioGpuProtocol.OkEdid, Hdr + 8 + 1024);
                byte[] edid = MakeEdid(Size());
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(Hdr), (uint)edid.Length);
                edid.CopyTo(output, Hdr + 8);
                return Ok(output);
            }
            case VirtioGpuProtocol.GetCapsetInfo:
                Need(Hdr + 4);
                if (U32(Hdr) >= (uint)(_backend?.CapsetCount ?? 0)) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "capset index");
                return ToBackend(req, VirtioGpuProtocol.ErrInvalidParameter);
            case VirtioGpuProtocol.ResourceCreate2d:
            {
                Need(Hdr + 16);
                uint id = U32(Hdr), format = U32(Hdr + 4), width = U32(Hdr + 8), height = U32(Hdr + 12);
                if (id == 0 || _resources.ContainsKey(id)) throw new GpuError(VirtioGpuProtocol.ErrInvalidResourceId, "create_2d");
                if (_resources.Count >= MaxResources) throw new GpuError(VirtioGpuProtocol.ErrOutOfMemory, $"create_2d: {MaxResources} resources held");
                if (!Formats.ContainsKey(format) || width == 0 || height == 0 || width > 16384 || height > 16384)
                    throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "create_2d");
                _resources[id] = new Resource(id, format, (int)width, (int)height);
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            case VirtioGpuProtocol.ResourceUnref:
            {
                Need(Hdr + 8);
                uint id = U32(Hdr);
                if (!_resources.TryGetValue(id, out Resource? res))
                {
                    if (_scanout3d?.Id == id) SetScanout(null);
                    return ToBackend(req, VirtioGpuProtocol.ErrInvalidResourceId);
                }
                if (_scanout?.Res == res) SetScanout(null);
                FreeHost(res);
                _resources.Remove(id);
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            case VirtioGpuProtocol.ResourceAttachBacking:
            {
                Need(Hdr + 8);
                if (!_resources.TryGetValue(U32(Hdr), out Resource? res)) return ToBackend(req, VirtioGpuProtocol.ErrInvalidResourceId);
                uint n = U32(Hdr + 4);
                if (n > (uint)((req.Length - Hdr - 8) / 16)) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, $"command 0x{type:x}: {req.Length} bytes");
                long size = _memory().Length;
                var backing = new VirtqBuffer[n];
                var starts = new long[n];
                long total = 0;
                for (int i = 0; i < n; i++)
                {
                    int at = Hdr + 8 + 16 * i;
                    ulong addr = BinaryPrimitives.ReadUInt64LittleEndian(req.AsSpan(at));
                    uint len = U32(at + 8);
                    if (addr > (ulong)size || len > (ulong)size - addr || len > int.MaxValue)
                        throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "backing outside memory");
                    backing[i] = new VirtqBuffer((long)addr, (int)len);
                    starts[i] = total;
                    total += len;
                }
                res.Backing = backing;
                res.Starts = starts;
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            case VirtioGpuProtocol.ResourceDetachBacking:
            {
                Need(Hdr + 8);
                if (!_resources.TryGetValue(U32(Hdr), out Resource? res)) return ToBackend(req, VirtioGpuProtocol.ErrInvalidResourceId);
                res.Backing = null;
                res.Starts = [];
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            case VirtioGpuProtocol.SetScanout:
            {
                Need(Hdr + 24);
                GpuRect r = Rect(Hdr);
                uint scanout = U32(Hdr + 16), id = U32(Hdr + 20);
                if (scanout != 0) throw new GpuError(VirtioGpuProtocol.ErrInvalidScanoutId, "set_scanout");
                if (id == 0 || r.Width == 0 || r.Height == 0)
                {
                    SetScanout(null);
                    // The backend presents its resources: it hears that nothing is shown now.
                    return _backend is not null ? ToBackend(req, VirtioGpuProtocol.OkNoData) : Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
                }
                if (!_resources.TryGetValue(id, out Resource? res))
                {
                    if (_backend?.Resource(id) is not { } size) throw new GpuError(VirtioGpuProtocol.ErrInvalidResourceId, "set_scanout");
                    if (Outside(r, size.Width, size.Height)) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "set_scanout rect");
                    SetScanout3d(id, r);
                    return ToBackend(req, VirtioGpuProtocol.ErrInvalidResourceId);
                }
                if (Outside(r, res.Width, res.Height)) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "set_scanout rect");
                if (res.Host is null)
                {
                    long need = (long)res.Width * res.Height * 4;
                    if (_hostBytes + need > MaxHostBytes) throw new GpuError(VirtioGpuProtocol.ErrOutOfMemory, $"set_scanout: a {need >> 20} MiB copy");
                    res.Host = new byte[need];
                    _hostBytes += need;
                    Transfer(res, new GpuRect(0, 0, res.Width, res.Height), 0);
                }
                SetScanout((res, r));
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            case VirtioGpuProtocol.TransferToHost2d:
            {
                Need(Hdr + 32);
                GpuRect r = Rect(Hdr);
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(req.AsSpan(Hdr + 16));
                if (!_resources.TryGetValue(U32(Hdr + 24), out Resource? res)) return ToBackend(req, VirtioGpuProtocol.ErrInvalidResourceId);
                if (Outside(r, res.Width, res.Height)) throw new GpuError(VirtioGpuProtocol.ErrInvalidParameter, "transfer rect");
                Stats.Transfers++;
                if (res.Host is not null && offset <= long.MaxValue / 2) Transfer(res, r, (long)offset);
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            case VirtioGpuProtocol.ResourceFlush:
            {
                Need(Hdr + 24);
                GpuRect r = Rect(Hdr);
                uint id = U32(Hdr + 16);
                if (!_resources.TryGetValue(id, out Resource? res))
                {
                    if (_scanout3d?.Id == id) Flushed(r);
                    return ToBackend(req, VirtioGpuProtocol.ErrInvalidResourceId);
                }
                if (_scanout?.Res == res) Flushed(r);
                return Ok(VirtioGpuProtocol.Response(VirtioGpuProtocol.OkNoData));
            }
            default:
                return ToBackend(req, VirtioGpuProtocol.ErrUnspec);
        }
    }

    void Flushed(GpuRect r)
    {
        Stats.Flushes++;
        try
        {
            _onFlush?.Invoke(r);
        }
        catch (Exception e)
        {
            _log($"[virtio-gpu] a flush handler failed: {e.Message}");
        }
    }

    /// <summary>A command for the backend (3D, or a resource the 2D model does not know), or <paramref name="code"/> without one.</summary>
    ValueTask<byte[]?> ToBackend(byte[] req, uint code)
    {
        IGpuBackend b = _backend ?? throw new GpuError(code, "no backend");
        Stats.Backend++;
        var context = new GpuBackendContext(_kernel, _memory(), id =>
        {
            lock (_host.Gate) return _resources.TryGetValue(id, out Resource? r) ? r.Backing : null;
        });
        return b.CommandAsync(req, context);
    }

    DisplaySize Size() => FitSize(_display.WantedSize());

    byte[] DisplayInfo()
    {
        byte[] output = VirtioGpuProtocol.Response(VirtioGpuProtocol.OkDisplayInfo, Hdr + MaxScanouts * 24);
        DisplaySize s = Size();
        _told = s;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(Hdr + 8), (uint)s.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(Hdr + 12), (uint)s.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(Hdr + 16), 1); // enabled
        return output;
    }

    /// <summary>A 2D resource's host copy on the scanout: read under the device's lock, so never torn.</summary>
    sealed class HostCopySource(VirtioGpu gpu, Resource res, GpuRect rect)
        : ScanoutSource(new DisplayMode(rect.Width, rect.Height, res.Width * 4, DisplayFormats.Xrgb8888))
    {
        public override bool CopyTo(Span<byte> destination)
        {
            int stride = res.Width * 4, start = rect.Y * stride + rect.X * 4;
            int n = (rect.Height - 1) * stride + rect.Width * 4;
            lock (gpu._host.Gate)
            {
                if (res.Host is not { } host) return false;
                host.AsSpan(start, n).CopyTo(destination);
            }
            return true;
        }
    }

    /// <summary>A backend's resource on the scanout: the backend reads it back, if it can.</summary>
    sealed class BackendSource(IGpuBackend backend, uint id, GpuRect rect)
        : ScanoutSource(new DisplayMode(rect.Width, rect.Height, rect.Width * 4, DisplayFormats.Xrgb8888))
    {
        public override bool CopyTo(Span<byte> destination)
        {
            try
            {
                return backend.ReadScanout(id, rect, destination, rect.Width * 4);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    void SetScanout((Resource Res, GpuRect Rect)? s)
    {
        (Resource Res, GpuRect Rect)? was = _scanout;
        _scanout = s;
        // A resource no longer scanned out gives its host copy back (made again from its backing if
        // it is scanned out later).
        if (was is { } old && old.Res != s?.Res) FreeHost(old.Res);
        if (_scanout3d is not null)
        {
            _scanout3d = null;
            if (s is null) _display.SetScanout(null, _host.AfterUnlock);
        }
        if (s is not { } now)
        {
            if (was is not null) _display.SetScanout(null, _host.AfterUnlock);
            return;
        }
        // The same picture again (a commit that set the scanout without a change): nothing to tell.
        if (was is { } w && w.Res == now.Res && w.Rect == now.Rect) return;
        _display.SetScanout(new HostCopySource(this, now.Res, now.Rect), _host.AfterUnlock);
    }

    void SetScanout3d(uint id, GpuRect rect)
    {
        (uint Id, GpuRect Rect)? was = _scanout3d;
        _scanout = null;
        _scanout3d = (id, rect);
        if (was is { } w && w.Id == id && w.Rect == rect) return;
        _display.SetScanout(new BackendSource(_backend!, id, rect), _host.AfterUnlock);
    }

    /// <summary>TRANSFER_TO_HOST_2D: the rectangle's rows from the backing (row h at offset + h * stride) into the host copy.</summary>
    void Transfer(Resource res, GpuRect r, long offset)
    {
        byte[] host = res.Host!;
        if (res.Backing is not { Length: > 0 }) return;
        GuestMemory mem = _memory();
        int stride = res.Width * 4, row = r.Width * 4;
        (int B, int G, int R) order = Formats[res.Format];
        bool direct = order == (0, 1, 2);
        byte[]? tmp = direct ? null : new byte[row];
        for (int h = 0; h < r.Height; h++)
        {
            int dst = (r.Y + h) * stride + r.X * 4;
            if (direct) Gather(res, mem, offset + (long)h * stride, host.AsSpan(dst, row));
            else
            {
                // Past the end of the backing a converted pixel is black, not the row before's.
                tmp!.AsSpan().Clear();
                Gather(res, mem, offset + (long)h * stride, tmp);
                for (int i = 0; i < row; i += 4)
                {
                    host[dst + i] = tmp![i + order.B];
                    host[dst + i + 1] = tmp[i + order.G];
                    host[dst + i + 2] = tmp[i + order.R];
                    host[dst + i + 3] = 0xff;
                }
            }
        }
        Stats.TransferBytes += (long)row * r.Height;
    }

    /// <summary>Copies dst.Length bytes at offset <paramref name="off"/> of the backing into <paramref name="dst"/> (bytes past the backing stay as they are).</summary>
    static void Gather(Resource res, GuestMemory mem, long off, Span<byte> dst)
    {
        VirtqBuffer[] back = res.Backing!;
        long[] starts = res.Starts;
        // The last entry that starts at or before off.
        int lo = 0, hi = starts.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (starts[mid] <= off) lo = mid;
            else hi = mid - 1;
        }
        int at = 0, n = dst.Length;
        for (int i = lo; n > 0 && i < back.Length; i++)
        {
            VirtqBuffer b = back[i];
            long skip = off - starts[i];
            if (skip < 0 || skip >= b.Length) continue;
            int k = (int)Math.Min(n, b.Length - skip);
            mem.Span(b.Address + skip, k).CopyTo(dst.Slice(at, k));
            at += k;
            off += k;
            n -= k;
        }
    }

    /// <summary>The transport state a snapshot keeps (devices.gpu, upstream's { transport }).</summary>
    internal static JsonObject SaveState(VirtioHost host) => new() { ["transport"] = host.SaveState() };

    static int RoundJs(double x) => (int)Math.Floor(x + 0.5);

    /// <summary>CVT-RB vertical blanking lines of a mode <paramref name="h"/> lines high at 60 Hz.</summary>
    static int CvtVblank(int h) => Math.Max(15, (int)Math.Ceiling(460e-6 * 60 * (h + 3) / (1 - 460e-6 * 60)));

    /// <summary>The EDID's pixel clock in 10 kHz units: (w + 160) x (h + vblank) at 60 Hz.</summary>
    static int EdidClock(int w, int h) => RoundJs((double)(w + 160) * (h + CvtVblank(h)) * 60 / 10000);

    /// <summary>
    /// The size the device offers for a wanted one (GET_DISPLAY_INFO and GET_EDID agree): whole
    /// pixels, 64 to 4095 a side, shrunk with its aspect kept until its 60 Hz pixel clock fits the
    /// EDID's 16 bits (virtio-gpu.ts fitGpuSize).
    /// </summary>
    public static DisplaySize FitSize(DisplaySize s)
    {
        int w = s.Width > 0 ? s.Width : 640, h = s.Height > 0 ? s.Height : 480;
        if (w > 4095 || h > 4095)
        {
            double k = Math.Min(4095.0 / w, 4095.0 / h);
            w = Math.Min(4095, RoundJs(w * k));
            h = Math.Min(4095, RoundJs(h * k));
        }
        w = Math.Max(64, w);
        h = Math.Max(64, h);
        while (EdidClock(w, h) > 0xffff)
        {
            w = Math.Max(64, (int)Math.Floor(w * 0.99));
            h = Math.Max(64, (int)Math.Floor(h * 0.99));
        }
        return new DisplaySize(w, h, s.Dpi);
    }

    /// <summary>
    /// An EDID 1.4 base block for one mode at 60 Hz (CVT reduced blanking timings), with the
    /// physical size from the DPI when known, named "unkernel" (virtio-gpu.ts makeEdid). The size
    /// must fit (<see cref="FitSize"/>).
    /// </summary>
    public static byte[] MakeEdid(DisplaySize s)
    {
        var e = new byte[128];
        new byte[] { 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00 }.CopyTo(e, 0);
        // Manufacturer "UNK" (5 bits per letter), product 1, serial 0, week 1 of 2026.
        int id = (21 << 10) | (14 << 5) | 11;
        e[8] = (byte)(id >> 8);
        e[9] = (byte)(id & 0xff);
        e[10] = 1;
        e[16] = 1;
        e[17] = 2026 - 1990;
        e[18] = 1;
        e[19] = 4;
        e[20] = 0xa5; // digital, 8 bits per colour, DisplayPort
        int w = Math.Min(4095, s.Width), h = Math.Min(4095, s.Height);
        int mmW = s.Dpi > 0 ? RoundJs(s.Width * 25.4 / s.Dpi) : 0, mmH = s.Dpi > 0 ? RoundJs(s.Height * 25.4 / s.Dpi) : 0;
        e[21] = (byte)Math.Min(255, RoundJs(mmW / 10.0));
        e[22] = (byte)Math.Min(255, RoundJs(mmH / 10.0));
        e[23] = 120; // gamma 2.2
        e[24] = 0x06; // RGB 4:4:4, sRGB default, preferred timing first
        // sRGB chromaticity.
        new byte[] { 0xee, 0x91, 0xa3, 0x54, 0x4c, 0x99, 0x26, 0x0f, 0x50, 0x54 }.CopyTo(e, 25);
        for (int i = 38; i < 54; i++) e[i] = 1; // no standard timings
        // Detailed timing: CVT-RB blanking.
        const int hb = 160, hfp = 48, hs = 32, vfp = 3, vs = 6;
        int vb = CvtVblank(h);
        int clock = Math.Min(0xffff, EdidClock(w, h));
        const int d = 54;
        e[d] = (byte)(clock & 0xff);
        e[d + 1] = (byte)(clock >> 8);
        e[d + 2] = (byte)(w & 0xff);
        e[d + 3] = hb & 0xff;
        e[d + 4] = (byte)(((w >> 8) << 4) | (hb >> 8));
        e[d + 5] = (byte)(h & 0xff);
        e[d + 6] = (byte)(vb & 0xff);
        e[d + 7] = (byte)(((h >> 8) << 4) | (vb >> 8));
        e[d + 8] = hfp;
        e[d + 9] = hs;
        e[d + 10] = (vfp << 4) | vs;
        e[d + 11] = 0;
        int dw = Math.Min(4095, mmW), dh = Math.Min(4095, mmH);
        e[d + 12] = (byte)(dw & 0xff);
        e[d + 13] = (byte)(dh & 0xff);
        e[d + 14] = (byte)(((dw >> 8) << 4) | (dh >> 8));
        e[d + 17] = 0x1a; // digital separate sync, +hsync, -vsync
        // Monitor name.
        const int n = 72;
        new byte[] { 0, 0, 0, 0xfc, 0 }.CopyTo(e, n);
        const string name = "unkernel\n   ";
        for (int i = 0; i < 13 && i < name.Length; i++) e[n + 5 + i] = (byte)name[i];
        // Two dummy descriptors.
        new byte[] { 0, 0, 0, 0x10, 0 }.CopyTo(e, 90);
        new byte[] { 0, 0, 0, 0x10, 0 }.CopyTo(e, 108);
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += e[i];
        e[127] = (byte)((256 - (sum & 0xff)) & 0xff);
        return e;
    }
}
