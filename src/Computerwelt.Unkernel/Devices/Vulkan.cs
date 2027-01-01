// Port of the host half of graphics/js/vk.ts: guest Vulkan.
//
//   guest app -> Vulkan loader -> libvulkan_kw.so (the guest's ICD)
//          -> AF_VSOCK, host CID 2, port 1018, one stream per VkInstance
//          -> VulkanHost (this file) -> IVulkanRenderer (the host's)
//
// Upstream's renderer (vk-host.ts, vk-exec.ts: the Vulkan subset of
// vk/PROTOCOL.md replayed on a WebGPU device, shaders through kwvk-naga.wasm,
// a SPIR-V to WGSL translator) runs where the page has navigator.gpu. This
// host has no WebGPU of its own, so the renderer is the host's
// (VulkanOptions.Renderer), as upstream's vk.device lets a caller give one.
// The host only routes: a renderer connection per guest stream, its bytes in
// any chunking, its replies in order; a renderer that ends a stream itself (a
// lost device, a bad frame) has it closed towards the guest once its last
// replies are sent. Renderer state is not in snapshots: a restore drops the
// connections (the guest's Vulkan programs see their link reset).
//
// The guest side is the ICD, which the base initramfs carries only when
// built with KW_VK=1; the kernel this package embeds was built with KW_VK=0,
// so its guest has no Vulkan driver, and only a kernel of the host's
// (KernelOptions.Module, Initrd) gives one. `kwbox vsock connect 1018` reaches
// the port from any guest.
namespace Computerwelt.Unkernel.Devices;

/// <summary>A renderer's side of one guest Vulkan stream (a VkInstance): vk-host.ts VkConnection.</summary>
public interface IVulkanConnection
{
    /// <summary>The guest's bytes, any chunking, in order (frames are the renderer's to reassemble).</summary>
    void Feed(ReadOnlySpan<byte> bytes);

    /// <summary>The stream ended (the guest closed it, or the kernel exited).</summary>
    void Close();
}

/// <summary>The guest's Vulkan renderer (vk/PROTOCOL.md "Host API"), supplied by the host (<see cref="VulkanOptions.Renderer"/>).</summary>
public interface IVulkanRenderer
{
    /// <summary>
    /// A new guest stream: <paramref name="send"/> takes reply bytes in order (any thread; never
    /// blocks), <paramref name="close"/> ends the stream from the renderer's side.
    /// </summary>
    IVulkanConnection Connect(Action<ReadOnlyMemory<byte>> send, Action close);
}

/// <summary>Guest Vulkan (<see cref="KernelOptions.Vulkan"/>).</summary>
public sealed record VulkanOptions
{
    /// <summary>The renderer the guest's ICD talks to. Required.</summary>
    public required IVulkanRenderer Renderer { get; init; }
}

/// <summary>Counters of the Vulkan link (vk.ts VkStats, without the renderer's).</summary>
public sealed class VulkanStats
{
    /// <summary>Guest streams being served now.</summary>
    public int Connections;
    /// <summary>Guest streams served in all.</summary>
    public long Opened;
    /// <summary>Bytes from the guest.</summary>
    public long BytesIn;
    /// <summary>Bytes to the guest.</summary>
    public long BytesOut;
    /// <summary>Guest streams reset at once because <see cref="VulkanHost"/> served as many as it serves at a time.</summary>
    public long Refused;
}

/// <summary>The guest's Vulkan renderer link: vsock port 1018 (<see cref="Kernel.Vulkan"/>, vk.ts VkHost).</summary>
public sealed class VulkanHost
{
    /// <summary>The vsock port the host's renderer listens on (vk.ts VK_PORT).</summary>
    public const uint Port = 1018;

    readonly Kernel _k;
    readonly IVulkanRenderer _renderer;
    readonly HashSet<VsockConnection> _conns = [];
    VsockListener? _listener;

    /// <summary>The most guest streams served at once (as <see cref="GlHost"/>'s links); more are reset.</summary>
    internal const int MaxLinks = 8;

    internal VulkanHost(Kernel k, VulkanOptions options)
    {
        _k = k;
        _renderer = options.Renderer;
    }

    /// <summary>Counters.</summary>
    public VulkanStats Stats { get; } = new();

    internal void Start()
    {
        _listener = _k.Vsock.Listen(Port);
        _ = AcceptLoop(_listener);
        _ = _k.Exited.ContinueWith(_ => Shutdown(), TaskScheduler.Default);
    }

    async Task AcceptLoop(VsockListener l)
    {
        while (await l.AcceptAsync().ConfigureAwait(false) is { } conn)
        {
            lock (_conns)
            {
                // Each stream is a renderer connection the host holds (and a device's worth of state on
                // the renderer's side): more than a few at once is a guest program holding them open, refused.
                if (_conns.Count >= MaxLinks)
                {
                    Interlocked.Increment(ref Stats.Refused);
                    conn.Reset();
                    continue;
                }
                _conns.Add(conn);
            }
            _ = Serve(conn);
        }
    }

    async Task Serve(VsockConnection conn)
    {
        Interlocked.Increment(ref Stats.Connections);
        Interlocked.Increment(ref Stats.Opened);
        IVulkanConnection? link = null;
        Task last = Task.CompletedTask;
        int ended = 0;
        void Send(ReadOnlyMemory<byte> bytes)
        {
            Interlocked.Add(ref Stats.BytesOut, bytes.Length);
            // Writes are queued in call order; a close waits for them (the renderer's last frame says why).
            Task t = conn.WriteAsync(bytes);
            lock (conn) last = t;
        }
        void CloseFromRenderer()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0) return;
            Task t;
            lock (conn) t = last;
            _ = t.ContinueWith(_ => conn.Close(), TaskScheduler.Default);
        }
        try
        {
            link = _renderer.Connect(Send, CloseFromRenderer);
            var buf = new byte[64 * 1024];
            for (;;)
            {
                int n = await conn.ReadAsync(buf).ConfigureAwait(false);
                if (n <= 0) break;
                Interlocked.Add(ref Stats.BytesIn, n);
                link.Feed(buf.AsSpan(0, n));
            }
        }
        catch (Exception e)
        {
            if (_k.Result is null) _k.Log($"[host] vk: the link broke: {e.Message}");
            conn.Reset();
        }
        finally
        {
            try
            {
                link?.Close();
            }
            catch (Exception e)
            {
                _k.Log($"[host] vk: closing a connection threw: {e.Message}");
            }
            if (Interlocked.Exchange(ref ended, 1) == 0)
            {
                Task t;
                lock (conn) t = last;
                _ = t.ContinueWith(_ => conn.Close(), TaskScheduler.Default);
            }
            lock (_conns) _conns.Remove(conn);
            Interlocked.Decrement(ref Stats.Connections);
        }
    }

    void Shutdown()
    {
        _listener?.Close();
        lock (_conns)
        {
            foreach (VsockConnection c in _conns) c.Reset();
        }
    }
}
