using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.Devices;

namespace Computerwelt.Unkernel.Tests;

/// <summary>A vtest renderer that answers each client's bytes upper-cased, and says when a client is fed, busy or closed.</summary>
public sealed class UpperRenderer : IVtestRenderer
{
    public readonly List<string> Events = [];
    public TaskCompletionSource? Busy;

    public IVtestClient Open(VtestClientLink link)
    {
        lock (Events) Events.Add($"open {link.Id}");
        return new Client(this, link);
    }

    sealed class Client(UpperRenderer r, VtestClientLink link) : IVtestClient
    {
        public ValueTask FeedAsync(ReadOnlyMemory<byte> bytes)
        {
            string s = Encoding.ASCII.GetString(bytes.Span);
            lock (r.Events) r.Events.Add($"feed {link.Id} {s}");
            if (s == "drop") link.Close("asked");
            else link.Reply(Encoding.ASCII.GetBytes(s.ToUpperInvariant()));
            return r.Busy is { } b ? new ValueTask(b.Task) : ValueTask.CompletedTask;
        }

        public void Close()
        {
            lock (r.Events) r.Events.Add($"close {link.Id}");
        }
    }
}

/// <summary>A Vulkan renderer that echoes each stream's bytes upper-cased, and closes the stream on "bye".</summary>
public sealed class EchoVulkan : IVulkanRenderer
{
    public int Connects, Closes;

    public IVulkanConnection Connect(Action<ReadOnlyMemory<byte>> send, Action close)
    {
        Interlocked.Increment(ref Connects);
        return new Conn(this, send, close);
    }

    sealed class Conn(EchoVulkan r, Action<ReadOnlyMemory<byte>> send, Action close) : IVulkanConnection
    {
        public void Feed(ReadOnlySpan<byte> bytes)
        {
            string s = Encoding.ASCII.GetString(bytes);
            send(Encoding.ASCII.GetBytes("vk:" + s.ToUpperInvariant()));
            if (s.Contains("bye", StringComparison.Ordinal)) close();
        }

        public void Close() => Interlocked.Increment(ref r.Closes);
    }
}

public class VtestStreamTests
{
    sealed class Pipe
    {
        public readonly Channel<byte[]> ToHost = Channel.CreateUnbounded<byte[]>();
        public readonly Channel<byte[]> FromHost = Channel.CreateUnbounded<byte[]>();
        byte[] _pending = [];

        public async ValueTask<int> Read(Memory<byte> m)
        {
            if (_pending.Length == 0)
            {
                if (!await ToHost.Reader.WaitToReadAsync()) return 0;
                _pending = await ToHost.Reader.ReadAsync();
            }
            int n = Math.Min(m.Length, _pending.Length);
            _pending.AsSpan(0, n).CopyTo(m.Span);
            _pending = _pending[n..];
            return n;
        }

        public async Task<(uint Id, byte Type, string Payload)> Next()
        {
            byte[] f = await FromHost.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(f.Length - 4, (int)BinaryPrimitives.ReadUInt32LittleEndian(f));
            return (BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(4)), f[8], Encoding.ASCII.GetString(f, 9, f.Length - 9));
        }
    }

    [Fact]
    public async Task TheStreamLink_CarriesClients_InOrder()
    {
        var renderer = new UpperRenderer();
        var host = new VtestStreamHost(renderer);
        var pipe = new Pipe();
        var logs = new List<string>();
        Task serve = host.ServeAsync(pipe.Read, b => pipe.FromHost.Writer.TryWrite(b), logs.Add);
        Assert.Equal((0u, VtestMux.Ready, ""), await pipe.Next());

        // Two clients, their messages split across and joined within chunks.
        byte[] all = [.. VtestMux.Frame(VtestMux.Open, 7), .. VtestMux.Frame(VtestMux.Data, 7, "abc"u8), .. VtestMux.Frame(VtestMux.Open, 9),
            .. VtestMux.Frame(VtestMux.Data, 9, "xyz"u8), .. VtestMux.Frame(VtestMux.Log, 0, "ready: vtest clients on /tmp/.virgl_test"u8)];
        pipe.ToHost.Writer.TryWrite(all[..3]);
        pipe.ToHost.Writer.TryWrite(all[3..20]);
        pipe.ToHost.Writer.TryWrite(all[20..]);
        Assert.Equal((7u, VtestMux.Data, "ABC"), await pipe.Next());
        Assert.Equal((9u, VtestMux.Data, "XYZ"), await pipe.Next());
        Assert.Equal(2, host.Stats.Clients);
        Assert.Equal(1, host.Stats.Streams);

        // Data for a client never opened is dropped; the renderer drops one; the bridge closes the other.
        pipe.ToHost.Writer.TryWrite(VtestMux.Frame(VtestMux.Data, 5, "lost"u8));
        pipe.ToHost.Writer.TryWrite(VtestMux.Frame(VtestMux.Data, 9, "drop"u8));
        Assert.Equal((9u, VtestMux.Close, ""), await pipe.Next());
        pipe.ToHost.Writer.TryWrite(VtestMux.Frame(VtestMux.Close, 7));
        pipe.ToHost.Writer.TryWrite(VtestMux.Frame(VtestMux.Open, 11));
        pipe.ToHost.Writer.Complete();
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["ready: vtest clients on /tmp/.virgl_test"], logs);
        Assert.Equal(["open 1", "feed 1 abc", "open 2", "feed 2 xyz", "feed 2 drop", "close 1", "open 3", "close 3"], renderer.Events);
        Assert.Equal(0, host.Stats.Clients);
        Assert.Equal(0, host.Stats.Streams);
        Assert.Equal(3, host.Stats.Opened);
    }

    /// <summary>Each client is a context in the host's renderer: a stream has so many, all streams together so many.</summary>
    [Fact]
    public async Task ClientsPastTheCaps_AreRefused()
    {
        const int per = VtestStreamHost.MaxClientsPerStream, all = VtestStreamHost.MaxClients;
        var renderer = new UpperRenderer();
        var host = new VtestStreamHost(renderer);
        static byte[] Opens(int from, int count) => [.. Enumerable.Range(from, count).SelectMany(i => VtestMux.Frame(VtestMux.Open, (uint)i))];
        async Task<(Pipe, Task)> Link(int opens)
        {
            var pipe = new Pipe();
            Task serve = host.ServeAsync(pipe.Read, b => pipe.FromHost.Writer.TryWrite(b));
            Assert.Equal((0u, VtestMux.Ready, ""), await pipe.Next());
            pipe.ToHost.Writer.TryWrite(Opens(1, opens));
            return (pipe, serve);
        }

        // One past a stream's: closed at once, and never given to the renderer.
        (Pipe first, Task served) = await Link(per + 1);
        Assert.Equal((per + 1u, VtestMux.Close, ""), await first.Next());
        Assert.Equal((per, 1L), (host.Stats.Clients, host.Stats.Refused));
        Assert.Equal(per, renderer.Events.Count);
        // One that closes frees its place.
        first.ToHost.Writer.TryWrite([.. VtestMux.Frame(VtestMux.Close, 1), .. Opens(per + 2, 1), .. VtestMux.Frame(VtestMux.Data, per + 2, "a"u8)]);
        Assert.Equal((per + 2u, VtestMux.Data, "A"), await first.Next());

        // The others' streams share what is left of the total.
        var links = new List<(Pipe Pipe, Task Serve)> { (first, served) };
        for (int n = per; n < all; n += per) links.Add(await Link(per));
        for (int i = 0; i < 1000 && Volatile.Read(ref host.Stats.Clients) < all; i++) await Task.Delay(10);
        Assert.Equal(all, host.Stats.Clients);
        links.Add(await Link(1));
        Assert.Equal((1u, VtestMux.Close, ""), await links[^1].Pipe.Next());
        Assert.Equal(all, host.Stats.Clients);
        foreach ((Pipe pipe, Task serve) in links)
        {
            pipe.ToHost.Writer.Complete();
            await serve.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, host.Stats.Clients);
    }

    [Fact]
    public async Task ABusyRenderer_StopsTheReads()
    {
        var renderer = new UpperRenderer { Busy = new TaskCompletionSource() };
        var host = new VtestStreamHost(renderer);
        var pipe = new Pipe();
        Task serve = host.ServeAsync(pipe.Read, b => pipe.FromHost.Writer.TryWrite(b));
        await pipe.Next();
        pipe.ToHost.Writer.TryWrite([.. VtestMux.Frame(VtestMux.Open, 1), .. VtestMux.Frame(VtestMux.Data, 1, "a"u8)]);
        pipe.ToHost.Writer.TryWrite(VtestMux.Frame(VtestMux.Data, 1, "b"u8));
        Assert.Equal((1u, VtestMux.Data, "A"), await pipe.Next());
        await Task.Delay(100);
        Assert.Equal(1, pipe.ToHost.Reader.Count);
        renderer.Busy.SetResult();
        Assert.Equal((1u, VtestMux.Data, "B"), await pipe.Next());
        pipe.ToHost.Writer.Complete();
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ABrokenFrame_EndsTheStream()
    {
        var renderer = new UpperRenderer();
        var host = new VtestStreamHost(renderer);
        var pipe = new Pipe();
        Task serve = host.ServeAsync(pipe.Read, b => pipe.FromHost.Writer.TryWrite(b));
        pipe.ToHost.Writer.TryWrite(VtestMux.Frame(VtestMux.Open, 1));
        pipe.ToHost.Writer.TryWrite([3, 0, 0, 0, 0, 0, 0]);
        await Assert.ThrowsAsync<InvalidDataException>(() => serve.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["open 1", "close 1"], renderer.Events);
    }
}

/// <summary>One booted machine with a virtio-gpu, guest GL and guest Vulkan, each served by a test renderer.</summary>
public sealed class GpuMachine : IAsyncLifetime
{
    public readonly UpperRenderer Gl = new();
    public readonly EchoVulkan Vulkan = new();
    public readonly List<string> Log = [];

    public LinuxSandbox Linux { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Linux = LinuxSandbox.CreateBuilder()
            .WithMemory(128)
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(60), MaxOutputBytes = 1 << 20 })
            .WithLog(m => { lock (Log) Log.Add(m); })
            .WithDisplay(new DisplayOptions { Size = new DisplaySize(800, 600, 96) })
            .WithGpu()
            .WithGl(new GlOptions { Renderer = Gl })
            .WithVulkan(new VulkanOptions { Renderer = Vulkan })
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class GpuGuestTests(GpuMachine machine) : IClassFixture<GpuMachine>
{
    LinuxSandbox Linux => machine.Linux;

    static async Task<string> Sh(LinuxSandbox linux, string script)
    {
        ExecResult r = await linux.ExecAsync(script);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout.ToString();
    }

    [Fact]
    public async Task TheGuestHasAVirtioGpu_WithTheDisplaysMode()
    {
        // The connector is probed when a KMS client asks (or on "detect"): then it has the EDID's mode.
        string s = await Sh(Linux, "ls /dev/dri; for c in /sys/class/drm/card0-*; do echo detect > $c/status; echo \"$c $(cat $c/status) $(head -1 $c/modes)\"; done");
        Assert.Contains("card0\nrenderD128\n", s, StringComparison.Ordinal);
        Assert.Contains("card0-Virtual-1 connected 800x600", s, StringComparison.Ordinal);
        string edid = await Sh(Linux, "od -An -v -tx1 /sys/class/drm/card0-*/edid | tr -d ' \\n'");
        Assert.Equal(Convert.ToHexStringLower(VirtioGpu.MakeEdid(new DisplaySize(800, 600, 96))), edid.Trim());
        VirtioGpu gpu = Linux.Kernel!.Gpu!;
        Assert.Equal(new DisplaySize(800, 600, 96), gpu.DisplaySize);
        Assert.Null(gpu.Backend);
        Assert.True(Linux.Kernel!.Display!.FramebufferEnabled);
        string drv = await Sh(Linux, "dmesg | grep -E 'kwvirtio|virtio_gpu|cap sets'");
        Assert.Contains("kwvirtio.0: virtio device 16", drv, StringComparison.Ordinal);
        Assert.Contains("number of cap sets: 0", drv, StringComparison.Ordinal);
        Assert.Contains("Initialized virtio_gpu", drv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuestGl_TheForwarderLinks_AndMakesItsVtestSocket()
    {
        GlHost gl = Linux.Kernel!.Gl!;
        Assert.True(gl.Linked.IsCompletedSuccessfully);
        Assert.Equal(1, gl.Streams.Stats.Streams);
        string s = await Sh(Linux, "test -S /tmp/.virgl_test && echo socket; tr '\\0' ' ' </proc/cmdline; echo; . /kw/layer/etc/profile.d/kw-gl.sh; echo \"driver=$GALLIUM_DRIVER\"");
        Assert.Contains("socket", s, StringComparison.Ordinal);
        Assert.Contains("kw.gl=1", s, StringComparison.Ordinal);
        // With a render node Mesa finds virtio_gpu by itself; without one, virpipe over the vtest link.
        bool render = (await Sh(Linux, "ls /dev/dri")).Contains("renderD", StringComparison.Ordinal);
        Assert.Contains(render ? "driver=\n" : "driver=virpipe", s, StringComparison.Ordinal);
        lock (machine.Log) Assert.Contains(machine.Log, l => l.StartsWith("[gl] ready: vtest clients on /tmp/.virgl_test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GuestVulkan_AStreamReachesTheRenderer()
    {
        string s = await Sh(Linux, "printf hello | kwbox vsock connect 1018");
        Assert.Equal("vk:HELLO", s);
        // The renderer ends a stream itself: the guest sees its end after the last reply.
        s = await Sh(Linux, "(printf bye; sleep 5) | kwbox vsock connect 1018; echo \" rc=$?\"");
        Assert.StartsWith("vk:BYE", s, StringComparison.Ordinal);
        VulkanHost vk = Linux.Kernel!.Vulkan!;
        Assert.Equal(2, vk.Stats.Opened);
        Assert.Equal(2, machine.Vulkan.Connects);
        Assert.True(vk.Stats.BytesIn >= 8);
    }

    [Fact]
    public async Task ASnapshot_KeepsTheTransport_AndARestoreNeedsTheGpu()
    {
        await Sh(Linux, "true");
        KernelSnapshot snap = await Linux.SnapshotAsync();
        var gpu = (JsonObject)snap.Devices["gpu"]!;
        var t = (JsonObject)gpu["transport"]![0]!;
        Assert.Equal(15, (int)t["status"]!);
        Assert.Equal(2, ((JsonArray)t["queues"]!).Count);
        Assert.True(snap.Devices.ContainsKey("display"));
        using var k = new Kernel(new KernelOptions { Restore = snap, Display = new DisplayOptions(), Log = _ => { } });
        var e = Assert.Throws<SnapshotException>(() => { _ = k.BootAsync(); });
        Assert.Contains("the snapshot has a gpu device, which this machine is not given", e.Message, StringComparison.Ordinal);
    }
}
