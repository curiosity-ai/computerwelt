using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Computerwelt.Unkernel.Devices;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// What the kernel (untrusted, as is any root process in the guest) and a snapshot file (untrusted input) can
/// make the host allocate or hold is bounded, and checked before anything of the size they name is made.
/// </summary>
public class HostBoundsTests
{
    /// <summary>A kernel that never boots, with a small memory the test writes through, for calling imports directly.</summary>
    static (Kernel Kernel, GuestMemory Memory) Unbooted(KernelOptions? options = null)
    {
        var k = new Kernel((options ?? new KernelOptions()) with { Log = _ => { } });
        var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, 16u, 16u));
        var mem = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type));
        typeof(Kernel).GetProperty("Memory", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(k, mem);
        return (k, mem);
    }

    // --- F: sizes the kernel names -------------------------------------------------------------

    [Fact]
    public void PollOneoff_RefusesACountItsSubscriptionsDoNotFitInMemory_BeforeAllocating()
    {
        (Kernel k, GuestMemory _) = Unbooted();
        using var _k = k;
        var wasi = new WasiHost(k, ["vmlinux"], []);
        var imports = new HostImports();
        wasi.Register(imports);
        HostFunc poll = imports.Get("wasi_snapshot_preview1", "poll_oneoff");
        int Poll(int nsubs, uint inp = 0x100, uint @out = 0x8000)
        {
            var r = new Value[1];
            poll([new Value((int)inp), new Value((int)@out), new Value(nsubs), new Value(0x10)], r);
            return r[0].Data.Int32;
        }
        Assert.Equal(WasiHost.ErrFault, Poll(int.MaxValue));
        Assert.Equal(WasiHost.ErrFault, Poll(100_000));
        Assert.Equal(WasiHost.ErrFault, Poll(2, inp: uint.MaxValue - 50));
        Assert.Equal(WasiHost.ErrInval, Poll(-1));
        Assert.Equal(WasiHost.ErrInval, Poll(0));
    }

    [Fact]
    public void VsockSend_RefusesALengthPastAPacket_BeforeAllocating()
    {
        (Kernel k, GuestMemory mem) = Unbooted();
        using var _k = k;
        var imports = new HostImports();
        k.VsockDev.Register(imports);
        HostFunc send = imports.Get("unkernel", "wasm_driver_vsock_send");
        var r = new Value[1];
        send([new Value(0x100), new Value(0x200), new Value(0x4000_0000)], r);
        Assert.Equal(-22, r[0].Data.Int32);
        send([new Value(0x100), new Value(0x200), new Value(-1)], r);
        Assert.Equal(-22, r[0].Data.Int32);
        // A payload outside memory is not copied (nor allocated for).
        Assert.Throws<ArgumentOutOfRangeException>(() => send([new Value(0x100), new Value((int)(mem.Length - 10)), new Value(100)], r));
    }

    [Fact]
    public void VsockRecv_RefusesANegativeLength_AndKeepsThePacket()
    {
        (Kernel k, GuestMemory mem) = Unbooted();
        using var _k = k;
        var imports = new HostImports();
        k.VsockDev.Register(imports);
        var r = new Value[1];
        imports.Get("unkernel", "wasm_driver_vsock_init")([new Value(3), new Value(65536 + 44)], r);
        // Nobody listens: the host answers with a reset, which waits for the guest.
        k.Vsock.Receive(Packet(5000, 4999, VsockProtocol.OpRequest, bufAlloc: 0));
        HostFunc recv = imports.Get("unkernel", "wasm_driver_vsock_recv"), len = imports.Get("unkernel", "wasm_driver_vsock_rx_len");
        recv([new Value(0x100), new Value(-1)], r);
        Assert.Equal(-22, r[0].Data.Int32);
        len([], r);
        int waiting = r[0].Data.Int32;
        Assert.True(waiting > 0);
        recv([new Value(0x100), new Value(waiting)], r);
        Assert.Equal(waiting, r[0].Data.Int32);
        Assert.Equal(VsockProtocol.OpRst, VsockProtocol.Decode(mem.Span(0x100, waiting).ToArray()).Op);
    }

    /// <summary>
    /// The kernel's WASI pointers are 32 bits in a memory that may have more: a buffer at the end of them
    /// is EFAULT, where its later fields once landed at address 0, and one past 2 GiB is an address like any other.
    /// </summary>
    [Fact]
    public void WasiBuffers_DoNotWrapAt4GiB()
    {
        if (!OperatingSystem.IsLinux()) return; // the memory is reserved, not committed, only here
        const long bytes = (1L << 32) + 65536;
        using var mapping = Wacs.Core.Runtime.Types.MappedMemory.CreateAnonymous(bytes, hugePages: false);
        using var k = new Kernel(new KernelOptions { Log = _ => { } });
        var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I64, bytes / 65536, bytes / 65536));
        var mem = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type, mapping));
        typeof(Kernel).GetProperty("Memory", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(k, mem);
        var imports = new HostImports();
        new WasiHost(k, ["vmlinux", "a=b"], []).Register(imports);
        int Call(string name, params int[] args)
        {
            var r = new Value[1];
            imports.Get("wasi_snapshot_preview1", name)([.. args.Select(a => new Value(a))], r);
            return r[0].Data.Int32;
        }
        mem.Span(0, 64).Fill(0xee);
        Assert.Equal(WasiHost.ErrFault, Call("fd_filestat_get", 1, -16));
        Assert.Equal(WasiHost.ErrFault, Call("fd_prestat_get", 3, -4));
        Assert.Equal(WasiHost.ErrFault, Call("args_get", 0x100, -8));
        Assert.Equal(WasiHost.ErrFault, Call("args_sizes_get", 0x100, -2));
        Assert.True(mem.Span(0, 64).IndexOfAnyExcept((byte)0xee) < 0, "written at address 0");

        const long high = 0x9000_0000;
        Assert.Equal(0, Call("args_sizes_get", unchecked((int)high), unchecked((int)high + 4)));
        Assert.Equal((2u, 12u), (mem.U32(high), mem.U32(high + 4)));
        Assert.Equal(0, Call("args_get", unchecked((int)high), unchecked((int)high + 16)));
        Assert.Equal("vmlinux\0a=b\0", Encoding.ASCII.GetString(mem.Span(high + 16, 12)));
        Assert.Equal((uint)high + 24, mem.U32(high + 4));
    }

    // --- G: what the host queues for a guest that does not read -------------------------------

    static byte[] Packet(uint guestPort, uint hostPort, ushort op, uint bufAlloc, ReadOnlySpan<byte> payload = default) =>
        VsockProtocol.Encode(new VsockProtocol.Header(VsockProtocol.GuestCid, VsockProtocol.HostCid, guestPort, hostPort, 0, VsockProtocol.TypeStream, op, 0, bufAlloc, 0), payload);

    [Fact]
    public async Task AConnectionWhoseGuestDoesNotRead_IsResetPastTheHostsQueueCap()
    {
        var host = new VsockHost(_ => { });
        using VsockListener l = host.Listen(4000);
        // The guest gives no credit: nothing written leaves the host.
        host.Receive(Packet(5000, 4000, VsockProtocol.OpRequest, bufAlloc: 0));
        VsockConnection c = (await l.AcceptAsync())!;
        // One write into an empty queue is the caller's own buffer, whatever its size.
        Task big = c.Write(new byte[VsockProtocol.MaxQueuedBytes + 1024]);
        Assert.False(big.IsCompleted);
        Assert.Equal(VsockProtocol.MaxQueuedBytes + 1024, c.QueuedBytes);
        // More is refused, and the connection reset.
        Task more = c.Write(new byte[16]);
        await Assert.ThrowsAsync<VsockException>(() => more);
        await Assert.ThrowsAsync<VsockException>(() => big);
        Assert.False(await c.Closed);
        Assert.Equal(0, c.QueuedBytes);

        // Below the cap, writes wait for credit as before.
        host.Receive(Packet(5001, 4000, VsockProtocol.OpRequest, bufAlloc: 0));
        VsockConnection d = (await l.AcceptAsync())!;
        var waiting = new List<Task>();
        for (int i = 0; i < 63; i++) waiting.Add(d.Write(new byte[1 << 20]));
        Assert.All(waiting, t => Assert.False(t.IsCompleted));
        Assert.False(d.Closed.IsCompleted);
        d.Reset();
    }

    // --- B: the Vulkan link ------------------------------------------------------------------

    sealed class NullRenderer : IVulkanRenderer
    {
        sealed class Conn : IVulkanConnection
        {
            public void Feed(ReadOnlySpan<byte> bytes) { }
            public void Close() { }
        }

        public IVulkanConnection Connect(Action<ReadOnlyMemory<byte>> send, Action close) => new Conn();
    }

    [Fact]
    public async Task TheVulkanLink_ServesAtMostEightStreams()
    {
        using var k = new Kernel(new KernelOptions { Vulkan = new VulkanOptions { Renderer = new NullRenderer() }, Log = _ => { } });
        VulkanHost vk = k.Vulkan!;
        vk.Start();
        for (uint p = 0; p < VulkanHost.MaxLinks + 4; p++)
            k.Vsock.Receive(Packet(6000 + p, VulkanHost.Port, VsockProtocol.OpRequest, bufAlloc: 1 << 18));
        for (int i = 0; i < 200 && Volatile.Read(ref vk.Stats.Refused) < 4; i++) await Task.Delay(10);
        Assert.Equal(4, Volatile.Read(ref vk.Stats.Refused));
        Assert.Equal(VulkanHost.MaxLinks, Volatile.Read(ref vk.Stats.Connections));
        // A stream that ends frees its place.
        k.Vsock.Receive(Packet(6000, VulkanHost.Port, VsockProtocol.OpRst, bufAlloc: 1 << 18));
        for (int i = 0; i < 200 && Volatile.Read(ref vk.Stats.Connections) == VulkanHost.MaxLinks; i++) await Task.Delay(10);
        k.Vsock.Receive(Packet(7000, VulkanHost.Port, VsockProtocol.OpRequest, bufAlloc: 1 << 18));
        for (int i = 0; i < 200 && Volatile.Read(ref vk.Stats.Opened) < VulkanHost.MaxLinks + 1; i++) await Task.Delay(10);
        Assert.Equal(VulkanHost.MaxLinks + 1, Volatile.Read(ref vk.Stats.Opened));
        Assert.Equal(4, Volatile.Read(ref vk.Stats.Refused));
    }

    // --- E: snapshot decoding ----------------------------------------------------------------

    static byte[] Snapshot(string header, uint? hlenOverride = null, byte[]? rest = null)
    {
        byte[] h = Encoding.UTF8.GetBytes(header);
        var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(KernelSnapshot.Magic));
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, hlenOverride ?? (uint)h.Length);
        ms.Write(u32);
        ms.Write(h);
        if (rest is not null) ms.Write(rest);
        return ms.ToArray();
    }

    /// <summary>A stream that cannot seek, so its length is not known to the decoder.</summary>
    sealed class Unseekable(byte[] bytes) : Stream
    {
        readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static void Refused(byte[] snapshot)
    {
        Assert.Throws<SnapshotException>(() => KernelSnapshot.Decode(snapshot));
        Assert.Throws<SnapshotException>(() => KernelSnapshot.Decode(new MemoryStream(snapshot)));
        Assert.Throws<SnapshotException>(() => KernelSnapshot.Decode(new Unseekable(snapshot)));
    }

    [Fact]
    public void AMalformedSnapshot_IsASnapshotException_AndItsSizesAreCheckedBeforeAllocating()
    {
        const string Ok = "\"version\":1,\"inputBytes\":0,\"memoryBytes\":0,\"chunks\":0";
        // The well-formed base decodes.
        Assert.Equal(0, KernelSnapshot.Decode(Snapshot("{" + Ok + "}")).MemoryBytes);
        // A header length of 4 GiB, and one past the end.
        Refused(Snapshot("{" + Ok + "}", hlenOverride: uint.MaxValue));
        Refused(Snapshot("{" + Ok + "}", hlenOverride: 1 << 20));
        // Not JSON; not an object; no version.
        Refused(Snapshot("{not json"));
        Refused(Snapshot("{\"version\":1}"));
        // Sizes of the wrong type, negative, or past a cap or the data.
        Refused(Snapshot("{\"version\":1,\"inputBytes\":\"x\",\"memoryBytes\":0,\"chunks\":0}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":-1,\"memoryBytes\":0,\"chunks\":0}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":2000000000,\"memoryBytes\":0,\"chunks\":0}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":1000000,\"memoryBytes\":0,\"chunks\":0}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":0,\"memoryBytes\":1125899906842624,\"chunks\":0}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":0,\"memoryBytes\":12345,\"chunks\":0}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":0,\"memoryBytes\":65536,\"chunks\":2}"));
        Refused(Snapshot("{\"version\":1,\"inputBytes\":0,\"memoryBytes\":1073741824,\"chunks\":1000}"));
        Refused(Snapshot("{" + Ok + ",\"jitBytes\":\"x\"}"));
        Refused(Snapshot("{" + Ok + ",\"jitBytes\":100000}"));
        // A chunk outside the memory.
        byte[] chunk = new byte[4 + 65536];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk, 7);
        chunk[10] = 1;
        Refused(Snapshot("{\"version\":1,\"inputBytes\":0,\"memoryBytes\":65536,\"chunks\":1}", rest: chunk));
        // Cut short.
        Refused(Snapshot("{" + Ok + "}")[..10]);
    }

    [Fact]
    public void MalformedHostFileSystemsInASnapshot_AreASnapshotException()
    {
        static System.Text.Json.Nodes.JsonNode Mounts(string fid) => System.Text.Json.Nodes.JsonNode.Parse(
            """{"next":2,"mounts":[{"path":"/mnt/a","readOnly":false,"export":{"name":"fs1","msize":8192,"fids":[""" + fid + "]}}]}")!;
        Assert.NotNull(MountTable.FromJson(Mounts("""{"fid":1,"path":"/","type":"dir"}""")));
        Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts("""{"fid":"one","path":"/","type":"dir"}""")));
        Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts("""{"fid":-1,"path":"/","type":"dir"}""")));
        Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts("""{"fid":1,"path":7,"type":"dir"}""")));
        Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts("""{"fid":1,"path":"/","type":"dir","open":{"read":"yes"}}""")));
        Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts("""{"fid":4294967296,"path":"/","type":"dir"}""")));
        // A path is what a walk makes: names from the root, none of them empty, "." or "..".
        Assert.NotNull(MountTable.FromJson(Mounts("""{"fid":1,"path":"/a/..b/.c","type":"file"}""")));
        foreach (string path in new[] { "", "a", "/..", "/a/../b", "/./a", "/a/.", "//a", "/a//b", "/a/" })
            Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts($$"""{"fid":1,"path":"{{path}}","type":"file"}""")));
        string many = string.Join(",", Enumerable.Range(0, NineP.P9.MaxFids + 1).Select(i => $$"""{"fid":{{i}},"path":"/","type":"dir"}"""));
        Assert.Throws<SnapshotException>(() => MountTable.FromJson(Mounts(many)));
    }

    // --- C: kernel stacks --------------------------------------------------------------------

    [Fact]
    public async Task AKernelPastItsStackCap_Ends_AndTheHostDoesNot()
    {
        using var k = new Kernel(new KernelOptions { Log = _ => { } });
        Task<ExitResult> exited = k.BootAsync();
        await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(2) });
        // Room for a few more tasks than the guest has now, and a program that starts many more.
        k.MaxStacks = k.LiveStacks + 24;
        _ = k.RunAsync("for i in $(seq 1 200); do sleep 60 & done; wait", options: new GuestExecOptions { Timeout = TimeSpan.FromMinutes(2) })
            .ContinueWith(_ => { }, TaskScheduler.Default);
        ExitResult r = await exited.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(ExitKind.Fatal, r.Kind);
        Assert.Contains("kernel stacks at once", r.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernelStacks_AreCountedForTheWholeProcess()
    {
        using var k = new Kernel(new KernelOptions { Log = _ => { } });
        _ = k.BootAsync();
        await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(2) });
        Assert.True(Kernel.ProcessLiveStacks >= k.LiveStacks);
        Assert.True(Kernel.MaxProcessStacks > Kernel.DefaultMaxStacks);
    }

    // --- D: files of guest memory ------------------------------------------------------------

    [Fact]
    public void GuestMemory_GoesToAFolderOnlyThisUserCanOpen()
    {
        if (OperatingSystem.IsWindows()) return;
        using var region = Wacs.Core.Runtime.Types.MappedMemory.Create(1 << 16);
        string folder = Wacs.Core.Runtime.Types.MappedMemory.ScratchDirectory;
        if (Environment.GetEnvironmentVariable("COMPUTERWELT_MEMORY_DIR") is { Length: > 0 }) return;
        Assert.DoesNotContain(Path.Combine(Path.GetTempPath(), "computerwelt-memory"), new[] { folder });
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
    }
}
