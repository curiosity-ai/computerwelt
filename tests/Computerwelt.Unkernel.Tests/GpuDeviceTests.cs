using System.Buffers.Binary;
using Computerwelt.Unkernel.Devices;
using Wacs.Core.Runtime;
using P = Computerwelt.Unkernel.Devices.VirtioGpuProtocol;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// kwvirtio and the virtio-gpu model without a kernel: a driver written here lays the split rings
/// out in a guest memory and calls the transport's imports as drivers/virtio/kwvirtio.c does.
/// </summary>
public class GpuDeviceTests
{
    /// <summary>The guest's side: rings in memory, commands as descriptor chains, the imports called by name.</summary>
    internal sealed class Driver
    {
        public readonly GuestMemory Memory;
        public readonly HostImports Imports = new();
        public readonly VirtioHost Host;
        public readonly List<string> Log = [];
        public int Raised;
        const int Num = 16;
        static readonly long[] Desc = [0x1000, 0x4000], Avail = [0x2000, 0x5000], Used = [0x3000, 0x6000];
        readonly int[] _availIdx = new int[2], _usedSeen = new int[2], _nextDesc = new int[2];
        long _next = 0x10000;

        public Driver(int pages = 64)
        {
            var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, (uint)pages, (uint)pages));
            Memory = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type));
            Host = new VirtioHost(() => Memory, () => Interlocked.Increment(ref Raised), m => { lock (Log) Log.Add(m); });
        }

        public Value Call(string name, params Value[] args)
        {
            var r = new Value[1];
            Imports.Get("unkernel", name)(args, r);
            return r[0];
        }

        /// <summary>Probe, features, both queues, DRIVER_OK (virtio_dev_probe's order).</summary>
        public void Start()
        {
            Host.Register(Imports);
            Assert.Equal(16, Call("wasm_driver_virtio_init", new Value(0)).Data.Int32);
            Assert.Equal(0, Call("wasm_driver_virtio_init", new Value(1)).Data.Int32);
            ulong features = (ulong)Call("wasm_driver_virtio_features", new Value(0)).Data.Int64;
            Assert.NotEqual(0UL, features & VirtioHost.FVersion1);
            Assert.Equal(-22, Call("wasm_driver_virtio_set_features", new Value(0), new Value((long)(features | 1UL << 40))).Data.Int32);
            Assert.Equal(0, Call("wasm_driver_virtio_set_features", new Value(0), new Value((long)features)).Data.Int32);
            Call("wasm_driver_virtio_status", new Value(0), new Value(1 | 2 | 8));
            for (int q = 0; q < 2; q++)
            {
                Assert.True(Call("wasm_driver_virtio_queue_max", new Value(0), new Value(q)).Data.Int32 >= Num);
                Assert.Equal(0, Call("wasm_driver_virtio_queue_set", new Value(0), new Value(q), new Value(Num), new Value(Desc[q]), new Value(Avail[q]), new Value(Used[q])).Data.Int32);
            }
            Assert.Equal(-22, Call("wasm_driver_virtio_queue_set", new Value(0), new Value(1), new Value(3), new Value(Desc[1]), new Value(Avail[1]), new Value(Used[1])).Data.Int32);
            Assert.Equal(0, Call("wasm_driver_virtio_queue_set", new Value(0), new Value(1), new Value(Num), new Value(Desc[1]), new Value(Avail[1]), new Value(Used[1])).Data.Int32);
            Call("wasm_driver_virtio_status", new Value(0), new Value(1 | 2 | 8 | 4));
        }

        public byte[] Config()
        {
            long at = Alloc(16);
            Call("wasm_driver_virtio_config", new Value(0), new Value(0), new Value(at), new Value(16), new Value(0));
            return Memory.Span(at, 16).ToArray();
        }

        public long Alloc(int n)
        {
            long at = _next;
            _next += (n + 15) & ~15;
            return at;
        }

        public void Put(long at, ReadOnlySpan<byte> bytes) => bytes.CopyTo(Memory.Span(at, bytes.Length));

        /// <summary>A command (one readable buffer) and room for its answer (one writable buffer); the response's address.</summary>
        public long Post(int q, byte[] req, int responseSize = 24, bool notify = true, ushort? head = null)
        {
            long r = Alloc(req.Length), w = Alloc(responseSize);
            Put(r, req);
            int d0 = _nextDesc[q], d1 = (d0 + 1) % Num;
            _nextDesc[q] = (d0 + 2) % Num;
            WriteDesc(q, d0, r, req.Length, 1, d1);
            WriteDesc(q, d1, w, responseSize, 2, 0);
            Memory.SetU16(Avail[q] + 4 + 2 * (_availIdx[q] % Num), head ?? (ushort)d0);
            _availIdx[q]++;
            Memory.SetU16(Avail[q] + 2, (ushort)_availIdx[q]);
            if (notify) Notify(q);
            return w;
        }

        void WriteDesc(int q, int i, long addr, int len, int flags, int next)
        {
            long d = Desc[q] + 16 * i;
            Memory.SetU64(d, (ulong)addr);
            Memory.SetU32(d + 8, (uint)len);
            Memory.SetU16(d + 12, (ushort)flags);
            Memory.SetU16(d + 14, (ushort)next);
        }

        public void Notify(int q) => Call("wasm_driver_virtio_notify", new Value(0), new Value(q));

        public int UsedIdx(int q) => Memory.U16(Used[q] + 2);

        /// <summary>Used-ring entries since the last call: (head, length).</summary>
        public List<(int Head, int Len)> TakeUsed(int q)
        {
            var list = new List<(int, int)>();
            int idx = UsedIdx(q);
            for (; _usedSeen[q] != idx; _usedSeen[q] = (_usedSeen[q] + 1) & 0xffff)
            {
                long e = Used[q] + 4 + 8 * (_usedSeen[q] % Num);
                list.Add(((int)Memory.U32(e), (int)Memory.U32(e + 4)));
            }
            return list;
        }

        public uint Type(long response) => Memory.U32(response);
    }

    static byte[] Cmd(uint type, int size, Action<byte[]>? fill = null, uint flags = 0, ulong fence = 0, uint ctx = 0)
    {
        var b = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(b, type);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), fence);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), ctx);
        fill?.Invoke(b);
        return b;
    }

    static void U32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);

    static byte[] Create2d(uint id, uint format, uint w, uint h) => Cmd(P.ResourceCreate2d, 40, b => { U32(b, 24, id); U32(b, 28, format); U32(b, 32, w); U32(b, 36, h); });

    static byte[] Attach(uint id, params (long Addr, int Len)[] entries) => Cmd(P.ResourceAttachBacking, 32 + 16 * entries.Length, b =>
    {
        U32(b, 24, id);
        U32(b, 28, (uint)entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(32 + 16 * i), (ulong)entries[i].Addr);
            U32(b, 40 + 16 * i, (uint)entries[i].Len);
        }
    });

    static byte[] Rect(uint type, int size, int x, int y, int w, int h, Action<byte[]>? rest = null) => Cmd(type, size, b =>
    {
        U32(b, 24, (uint)x);
        U32(b, 28, (uint)y);
        U32(b, 32, (uint)w);
        U32(b, 36, (uint)h);
        rest?.Invoke(b);
    });

    static byte[] SetScanout(uint id, int w, int h) => Rect(P.SetScanout, 48, 0, 0, w, h, b => { U32(b, 40, 0); U32(b, 44, id); });

    static byte[] Transfer(uint id, int x, int y, int w, int h, ulong offset) => Rect(P.TransferToHost2d, 56, x, y, w, h, b =>
    {
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(40), offset);
        U32(b, 48, id);
    });

    static byte[] Flush(uint id, int w, int h) => Rect(P.ResourceFlush, 48, 0, 0, w, h, b => U32(b, 40, id));

    static (Driver Driver, VirtioGpu Gpu, Display Display, Kernel Kernel) Make(IGpuBackend? backend = null, Action<GpuRect>? onFlush = null, DisplaySize? size = null)
    {
        var drv = new Driver();
        var k = new Kernel(new KernelOptions { Vsock = false, Log = _ => { } });
        var display = new Display(k, new DisplayOptions { Size = size ?? new DisplaySize(320, 240, 96) }, framebuffer: false);
        var gpu = new VirtioGpu(null, () => drv.Memory, drv.Host, display, new GpuOptions { Backend = backend, OnFlush = onFlush }, m => { lock (drv.Log) drv.Log.Add(m); });
        drv.Host.Add(gpu);
        drv.Start();
        return (drv, gpu, display, k);
    }

    /// <summary>
    /// What a guest program can make the host hold is bounded: a command longer than 1 MiB is
    /// refused before it is copied, and no more than 4096 resources exist at once.
    /// </summary>
    [Fact]
    public void Commands_AndResources_AreBounded()
    {
        (Driver drv, VirtioGpu _, Display _, Kernel k) = Make();
        using var _k = k;
        byte[] huge = Cmd(P.ResourceCreate2d, (1 << 20) + 64, b => { U32(b, 24, 1); U32(b, 28, 2); U32(b, 32, 4); U32(b, 36, 2); });
        Assert.Equal(P.ErrOutOfMemory, drv.Type(drv.Post(0, huge)));
        for (uint id = 1; id <= 4096; id++)
            Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, Create2d(id, 2, 1, 1))));
        Assert.Equal(P.ErrOutOfMemory, drv.Type(drv.Post(0, Create2d(5000, 2, 1, 1))));
        drv.TakeUsed(0);
    }

    [Fact]
    public void FitSize_AndTheEdid_MatchUpstream()
    {
        Assert.Equal(new DisplaySize(800, 600, 96), VirtioGpu.FitSize(new DisplaySize(800, 600, 96)));
        Assert.Equal(new DisplaySize(640, 480), VirtioGpu.FitSize(new DisplaySize(0, 0)));
        Assert.Equal(new DisplaySize(64, 64), VirtioGpu.FitSize(new DisplaySize(10, 10)));
        DisplaySize big = VirtioGpu.FitSize(new DisplaySize(8000, 8000));
        Assert.True(big.Width <= 4095 && big.Height <= 4095 && big.Width == big.Height, big.ToString());
        DisplaySize wide = VirtioGpu.FitSize(new DisplaySize(3840, 2400));
        Assert.True(wide.Width <= 3840 && wide.Height <= 2400);

        byte[] e = VirtioGpu.MakeEdid(new DisplaySize(1280, 720, 96));
        Assert.Equal(128, e.Length);
        Assert.Equal(new byte[] { 0, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0 }, e[..8]);
        Assert.Equal(0, e.Sum(b => b) & 0xff);
        // The detailed timing's active size, and the physical size from 96 dpi (339 x 191 mm).
        Assert.Equal(1280, e[56] | (e[58] >> 4) << 8);
        Assert.Equal(720, e[59] | (e[61] >> 4) << 8);
        Assert.Equal(34, e[21]);
        Assert.Equal(19, e[22]);
        Assert.Equal(339, e[66] | (e[68] >> 4) << 8);
        Assert.Equal("unkernel", System.Text.Encoding.ASCII.GetString(e, 77, 8));
        // "UNK"
        Assert.Equal(((21 << 10) | (14 << 5) | 11) >> 8, e[8]);
    }

    [Fact]
    public void TheDriverProbes_ReadsTheDisplay_AndTheEdid()
    {
        (Driver drv, VirtioGpu gpu, _, _) = Make();
        byte[] cfg = drv.Config();
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(8))); // num_scanouts
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(12))); // num_capsets: 2D

        long info = drv.Post(0, Cmd(P.GetDisplayInfo, 24), 24 + 16 * 24);
        Assert.Equal(P.OkDisplayInfo, drv.Type(info));
        Assert.Equal(320u, drv.Memory.U32(info + 32));
        Assert.Equal(240u, drv.Memory.U32(info + 36));
        Assert.Equal(1u, drv.Memory.U32(info + 40));
        Assert.Equal(new DisplaySize(320, 240, 96), gpu.DisplaySize);

        long edid = drv.Post(0, Cmd(P.GetEdid, 32), 24 + 8 + 1024);
        Assert.Equal(P.OkEdid, drv.Type(edid));
        Assert.Equal(128u, drv.Memory.U32(edid + 24));
        Assert.Equal(VirtioGpu.MakeEdid(new DisplaySize(320, 240, 96)), drv.Memory.Span(edid + 32, 128).ToArray());

        // A scanout other than 0.
        long bad = drv.Post(0, Cmd(P.GetEdid, 32, b => U32(b, 24, 1)));
        Assert.Equal(P.ErrInvalidScanoutId, drv.Type(bad));
        List<(int Head, int Len)> used = drv.TakeUsed(0);
        Assert.Equal(3, used.Count);
        Assert.Equal(24 + 16 * 24, used[0].Len);
        Assert.True(drv.Raised >= 3);
        Assert.Equal(1, drv.Call("wasm_driver_virtio_interrupt", new Value(0)).Data.Int32);
        Assert.Equal(0, drv.Call("wasm_driver_virtio_interrupt", new Value(0)).Data.Int32);
    }

    [Fact]
    public void ADumbBufferOnTheScanout_ReachesTheDisplay()
    {
        var flushes = new List<GpuRect>();
        (Driver drv, VirtioGpu gpu, Display display, _) = Make(onFlush: flushes.Add);
        var modes = new List<DisplayMode?>();
        display.ModeChanged += modes.Add;
        // 4x2 B8G8R8X8, its backing in two pieces that split the first row.
        long a = drv.Alloc(6), b = drv.Alloc(26);
        byte[] pixels = new byte[32];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(4 * i), 0x00102030u + (uint)i);
        drv.Put(a, pixels.AsSpan(0, 6));
        drv.Put(b, pixels.AsSpan(6));
        Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, Create2d(7, 2, 4, 2))));
        Assert.Equal(P.ErrInvalidResourceId, drv.Type(drv.Post(0, Create2d(7, 2, 4, 2))));
        Assert.Equal(P.ErrInvalidParameter, drv.Type(drv.Post(0, Create2d(8, 99, 4, 2))));
        Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, Attach(7, (a, 6), (b, 26)))));
        Assert.Null(display.Mode);
        Assert.Equal(P.ErrInvalidParameter, drv.Type(drv.Post(0, SetScanout(7, 5, 2))));
        Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, SetScanout(7, 4, 2))));
        Assert.Equal(new DisplayMode(4, 2, 16, DisplayFormats.Xrgb8888), display.Mode);
        Assert.True(display.ScanoutActive);
        Assert.Equal(display.Mode, gpu.ScanoutMode);
        DisplayFrame f = display.ReadFrame()!;
        Assert.Equal(pixels, f.Pixels);
        Assert.Equal(0xff102037u, f[3, 1]);

        // The guest draws: nothing shows until it transfers the rows; a flush counts a frame.
        BinaryPrimitives.WriteUInt32LittleEndian(drv.Memory.Span(b + 18, 4), 0x00aabbcc); // pixel (2, 1): byte 24, the second piece from byte 6
        Assert.Equal(0xff102036u, display.ReadFrame()![2, 1]);
        Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, Transfer(7, 0, 1, 4, 1, 16))));
        Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, Flush(7, 4, 2))));
        Assert.Equal(0xffaabbccu, display.ReadFrame()![2, 1]);
        Assert.Equal([new GpuRect(0, 0, 4, 2)], flushes);
        Assert.Equal(1, gpu.Stats.Flushes);
        Assert.Equal(16, gpu.Stats.TransferBytes - 32);
        byte[] rgba = display.ReadRgba(out DisplayMode m)!;
        Assert.Equal(4, m.Width);
        Assert.Equal(new byte[] { 0xaa, 0xbb, 0xcc, 0xff }, rgba.AsSpan(24, 4).ToArray());

        // The resource goes: kwfb has the display back (here: none).
        Assert.Equal(1, gpu.ResourceCount);
        Assert.Equal(P.OkNoData, drv.Type(drv.Post(0, Cmd(P.ResourceUnref, 32, c => U32(c, 24, 7)))));
        Assert.Null(display.Mode);
        Assert.False(display.ScanoutActive);
        Assert.Null(display.ReadFrame());
        Assert.Equal(0, gpu.ResourceCount);
        Assert.Equal([new DisplayMode(4, 2, 16, DisplayFormats.Xrgb8888), null], modes);
    }

    [Fact]
    public void OtherFormats_AreConvertedToXrgb()
    {
        (Driver drv, _, Display display, _) = Make();
        long a = drv.Alloc(8);
        drv.Put(a, [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88]); // R8G8B8A8: R=11 G=22 B=33
        drv.Post(0, Create2d(1, 67, 2, 1));
        drv.Post(0, Attach(1, (a, 8)));
        drv.Post(0, SetScanout(1, 2, 1));
        DisplayFrame f = display.ReadFrame()!;
        Assert.Equal(0xff112233u, f[0, 0]);
        Assert.Equal(0xff556677u, f[1, 0]);
    }

    [Fact]
    public void AConvertedFormat_IsBlackPastItsBacking()
    {
        (Driver drv, _, Display display, _) = Make();
        long a = drv.Alloc(8);
        drv.Put(a, [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88]);
        drv.Post(0, Create2d(1, 67, 2, 2));
        drv.Post(0, Attach(1, (a, 8)));           // the first row only
        drv.Post(0, SetScanout(1, 2, 2));
        DisplayFrame f = display.ReadFrame()!;
        Assert.Equal(0xff556677u, f[1, 0]);
        Assert.Equal(0xff000000u, f[0, 1]);
        Assert.Equal(0xff000000u, f[1, 1]);
    }

    [Fact]
    public void WithoutABackend_3dCommandsFail_AndFencesAreEchoed()
    {
        (Driver drv, VirtioGpu gpu, _, _) = Make();
        long r = drv.Post(0, Cmd(P.CtxCreate, 24 + 72, flags: P.FlagFence, fence: 0x1122334455, ctx: 3));
        Assert.Equal(P.ErrUnspec, drv.Type(r));
        Assert.Equal(P.FlagFence, drv.Memory.U32(r + 4));
        Assert.Equal(0x1122334455ul, drv.Memory.U64(r + 8));
        Assert.Equal(3u, drv.Memory.U32(r + 16));
        Assert.Equal(P.ErrInvalidParameter, drv.Type(drv.Post(0, Cmd(P.GetCapsetInfo, 32))));
        Assert.Equal(P.ErrInvalidParameter, drv.Type(drv.Post(0, new byte[8])));
        Assert.Equal(3, gpu.Stats.Errors);
        // The cursor queue: taken and given back.
        drv.Post(1, Cmd(P.MoveCursor, 56));
        Assert.Single(drv.TakeUsed(1));
        Assert.Equal(1, gpu.Stats.Cursor);
    }

    [Fact]
    public void AMalformedChain_StopsTheDevice()
    {
        (Driver drv, VirtioGpu gpu, _, _) = Make();
        drv.Post(0, Cmd(P.GetDisplayInfo, 24), 408, head: 40);
        Assert.Contains(drv.Log, l => l.Contains("head 40 out of range", StringComparison.Ordinal));
        long r = drv.Post(0, Cmd(P.GetDisplayInfo, 24), 408);
        Assert.Equal(0u, drv.Type(r));
        Assert.Equal(0, gpu.Stats.Commands);
    }

    sealed class LateBackend : IGpuBackend
    {
        public readonly List<(uint Type, TaskCompletionSource<byte[]?> Answer)> Calls = [];

        public ulong Features => P.FeatureVirgl;

        public int CapsetCount => 2;

        public ValueTask<byte[]?> CommandAsync(ReadOnlyMemory<byte> command, GpuBackendContext context)
        {
            var t = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Calls) Calls.Add((BinaryPrimitives.ReadUInt32LittleEndian(command.Span), t));
            return new ValueTask<byte[]?>(t.Task);
        }

        public GpuResourceSize? Resource(uint resourceId) => null;

        public string Blocker() => "virtio-gpu contexts";
    }

    static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("waited for " + what);
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ABackendAnswersLater_FencedInOrder_UnfencedHoldingTheQueue()
    {
        var backend = new LateBackend();
        (Driver drv, VirtioGpu gpu, _, _) = Make(backend);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(drv.Config().AsSpan(12)));
        Assert.NotEqual(0L, drv.Call("wasm_driver_virtio_features", new Value(0)).Data.Int64 & (long)P.FeatureVirgl);
        Assert.Equal("virtio-gpu contexts", ((IVirtioDeviceModel)gpu).Held());

        // Two fenced commands answered in reverse order go back in the order they came.
        long f1 = drv.Post(0, Cmd(P.Submit3d, 32, flags: P.FlagFence, fence: 1));
        long f2 = drv.Post(0, Cmd(P.Submit3d, 32, flags: P.FlagFence, fence: 2));
        Assert.Equal(2, backend.Calls.Count);
        Assert.Contains("virtio-gpu commands", drv.Host.Blocker(), StringComparison.Ordinal);
        backend.Calls[1].Answer.SetResult(P.Response(P.OkNoData));
        await Task.Delay(50);
        Assert.Empty(drv.TakeUsed(0));
        backend.Calls[0].Answer.SetResult(P.Response(P.OkNoData));
        await Until(() => drv.UsedIdx(0) == 2, "both fences");
        List<(int Head, int Len)> used = drv.TakeUsed(0);
        Assert.Equal([0, 2], used.Select(u => u.Head));
        Assert.Equal(1ul, drv.Memory.U64(f1 + 8));
        Assert.Equal(2ul, drv.Memory.U64(f2 + 8));

        // An unfenced command holds the queue: the one after it waits for its answer.
        long u1 = drv.Post(0, Cmd(P.CtxCreate, 96));
        long u2 = drv.Post(0, Cmd(P.GetDisplayInfo, 24), 408);
        Assert.Equal(3, backend.Calls.Count);
        Assert.Equal(0u, drv.Type(u2));
        backend.Calls[2].Answer.SetException(new InvalidOperationException("no context"));
        await Until(() => drv.UsedIdx(0) == 4, "the held queue");
        Assert.Equal(P.ErrUnspec, drv.Type(u1));
        Assert.Equal(P.OkDisplayInfo, drv.Type(u2));
        Assert.Equal("virtio-gpu contexts", drv.Host.Blocker());

        // A reset drops what is still to come.
        drv.Post(0, Cmd(P.Submit3d, 32, flags: P.FlagFence, fence: 9));
        drv.Call("wasm_driver_virtio_status", new Value(0), new Value(0));
        backend.Calls[3].Answer.SetResult(P.Response(P.OkNoData));
        await Task.Delay(50);
        Assert.Equal(4, drv.UsedIdx(0));
    }

    [Fact]
    public void TheTransport_IsSavedAndRestored()
    {
        (Driver drv, _, _, _) = Make();
        drv.Post(0, Cmd(P.GetDisplayInfo, 24), 408);
        System.Text.Json.Nodes.JsonArray saved = drv.Host.SaveState();
        var t = (System.Text.Json.Nodes.JsonObject)saved[0]!;
        Assert.Equal(15, (int)t["status"]!);
        Assert.Equal(1, (int)t["queues"]![0]!["lastAvail"]!);
        Assert.Equal(16, (int)t["queues"]![1]!["num"]!);

        // A fresh host over the same memory takes the rings where they were.
        var k = new Kernel(new KernelOptions { Vsock = false, Log = _ => { } });
        var host = new VirtioHost(() => drv.Memory, () => { }, _ => { });
        var gpu = new VirtioGpu(null, () => drv.Memory, host, new Display(k, new DisplayOptions(), framebuffer: false), new GpuOptions(), _ => { });
        host.Add(gpu);
        var imports = new HostImports();
        host.Register(imports);
        host.RestoreState(System.Text.Json.Nodes.JsonNode.Parse(saved.ToJsonString())!.AsArray());
        Assert.True(host.Probed);
        drv.Post(0, Cmd(P.GetDisplayInfo, 24), 408, notify: false);
        imports.Get("unkernel", "wasm_driver_virtio_notify")([new Value(0), new Value(0)], new Value[1]);
        Assert.Equal(2, drv.UsedIdx(0));
    }
}
