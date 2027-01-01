// Port of graphics/js/gl-stream.ts and the host half of graphics/js/gl.ts: guest GL
// over the vtest link.
//
//   guest: GL program -> Mesa virpipe (GALLIUM_DRIVER=virpipe) -> /tmp/.virgl_test
//          -> kwbox vtest (gl/bridge/vtest-bridge.c, in the base's kw layer)
//          -> AF_VSOCK, host CID 2, port 1019
//   host:  VsockHost -> GlHost / VtestStreamHost (this file) -> IVtestRenderer
//
// One byte stream carries every client of one bridge, each message after its
// u32 length: u32 length, u32 client id, u8 type (OPEN, DATA, CLOSE, READY,
// LOG), payload. The host says READY at once (the bridge then makes its vtest
// socket), the bridge opens a client per vtest connection and carries its
// bytes in the "inline" vtest dialect (protocol version 3 with no file
// descriptors: the bridge copies each resource's memfd in and out of the
// stream itself). A renderer that is busy (FeedAsync not complete) stops the
// host reading the stream, so vsock credit holds the bridge; the reply
// direction is never held up.
//
// The renderer is the host's: upstream's is virglrenderer compiled to wasm on
// a WebGL2 context, which this host has none of, so GlOptions.Renderer is
// required (upstream's gl.renderer, "a vtest renderer of your own ... works on
// any platform"). Renderer state is not in a snapshot: a restore resets the
// link, which ends the guest's GL clients; the forwarder reconnects every
// second, so a restored guest finds the new host by itself.
using System.Buffers.Binary;
using System.Text;

namespace Computerwelt.Unkernel.Devices;

/// <summary>
/// One vtest client of the guest (a vtest connection: a GL program's Mesa), as the host gives it
/// to a renderer: where its replies go.
/// </summary>
public sealed class VtestClientLink
{
    readonly Action<int, byte[]> _reply;
    readonly Action<int, string> _close;

    internal VtestClientLink(int id, Action<int, byte[]> reply, Action<int, string> close)
    {
        Id = id;
        _reply = reply;
        _close = close;
    }

    /// <summary>The client's id, unique for the host's lifetime.</summary>
    public int Id { get; }

    /// <summary>Reply bytes to the client, in order (any thread; never blocks).</summary>
    public void Reply(ReadOnlySpan<byte> bytes) => _reply(Id, bytes.ToArray());

    /// <summary>The renderer drops the client (the guest's Mesa sees its vtest socket end).</summary>
    public void Close(string why) => _close(Id, why);
}

/// <summary>A renderer's side of one vtest client (gl-stream.ts VtestRenderer, per client).</summary>
public interface IVtestClient
{
    /// <summary>The client's bytes, any chunking, in order. Not complete: busy, the host feeds no more until it is.</summary>
    ValueTask FeedAsync(ReadOnlyMemory<byte> bytes);

    /// <summary>The client is gone: free its context and resources.</summary>
    void Close();
}

/// <summary>
/// A vtest renderer (gl/bridge/README.md, "The renderer in the page"): virglrenderer or anything
/// that speaks the inline vtest dialect. Supplied by the host (<see cref="GlOptions.Renderer"/>).
/// </summary>
public interface IVtestRenderer
{
    /// <summary>A new client; <paramref name="link"/> is where its replies go.</summary>
    IVtestClient Open(VtestClientLink link);
}

/// <summary>Guest GL (<see cref="KernelOptions.Gl"/>): the renderer, and whether the host starts the guest's forwarder.</summary>
public sealed record GlOptions
{
    /// <summary>The vtest renderer the guest's GL programs render through. Required.</summary>
    public required IVtestRenderer Renderer { get; init; }

    /// <summary>
    /// Start the guest's forwarder (<c>kwbox vtest bridge --link vsock:2:1019 --daemon</c>, as root)
    /// once the guest runs (<see cref="LinuxSandbox"/> does, after the boot). Default true.
    /// </summary>
    public bool Forwarder { get; init; } = true;
}

/// <summary>Counters of the vtest link (gl-stream.ts StreamHostStats).</summary>
public sealed class VtestStats
{
    /// <summary>Bridges being served now.</summary>
    public int Streams;
    /// <summary>Clients open now, over all streams.</summary>
    public int Clients;
    /// <summary>Clients opened since the start.</summary>
    public long Opened;
    /// <summary>Clients refused, past <see cref="VtestStreamHost.MaxClientsPerStream"/> or <see cref="VtestStreamHost.MaxClients"/>.</summary>
    public long Refused;
}

/// <summary>The stream link's message types (gl-stream.ts MUX).</summary>
public static class VtestMux
{
#pragma warning disable CS1591 // gl/bridge's names
    public const byte Open = 1, Data = 2, Close = 3, Ready = 4, Log = 5;
#pragma warning restore CS1591

    /// <summary>
    /// The largest message the link takes: 64 MiB (a 4096 x 4096 RGBA texture). Upstream takes 512 MiB,
    /// where it costs one browser tab; here a connection buffered that much of an unfinished frame (and
    /// twice it while growing) in a process every tenant shares.
    /// </summary>
    public const int MaxMessage = 64 << 20;

    /// <summary>One message for the stream link: u32 length, u32 client id, u8 type, payload.</summary>
    public static byte[] Frame(byte type, uint id, ReadOnlySpan<byte> payload = default)
    {
        int n = 5 + payload.Length;
        var f = new byte[4 + n];
        BinaryPrimitives.WriteUInt32LittleEndian(f, (uint)n);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), id);
        f[8] = type;
        payload.CopyTo(f.AsSpan(9));
        return f;
    }
}

/// <summary>Cuts a byte stream into the link's messages, each without its length (gl-stream.ts Deframer).</summary>
internal sealed class VtestDeframer
{
    byte[] _b = new byte[1 << 16];
    int _r, _w;

    public void Push(ReadOnlySpan<byte> chunk)
    {
        if (_w + chunk.Length > _b.Length)
        {
            Buffer.BlockCopy(_b, _r, _b, 0, _w - _r);
            _w -= _r;
            _r = 0;
            if (_w + chunk.Length > _b.Length)
            {
                // Doubled, but never past what one message needs (Next refuses a longer one).
                var b = new byte[Math.Min(Math.Max(_b.Length * 2, _w + chunk.Length), Math.Max(_w + chunk.Length, VtestMux.MaxMessage + 4))];
                Buffer.BlockCopy(_b, 0, b, 0, _w);
                _b = b;
            }
        }
        chunk.CopyTo(_b.AsSpan(_w));
        _w += chunk.Length;
    }

    /// <summary>The next whole message (a copy), or null. Throws on a length out of range.</summary>
    public byte[]? Next()
    {
        if (_w - _r < 4) return null;
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(_r));
        if (n < 5 || n > VtestMux.MaxMessage) throw new InvalidDataException($"stream frame of {n} bytes");
        if (_w - _r - 4 < n) return null;
        byte[] m = _b.AsSpan(_r + 4, (int)n).ToArray();
        _r += 4 + (int)n;
        if (_r == _w) _r = _w = 0;
        return m;
    }
}

/// <summary>
/// The far end of vtest-bridge's stream link (gl-stream.ts StreamHost): drives one renderer, which
/// may serve several streams (a bridge that reconnects).
/// </summary>
public sealed class VtestStreamHost
{
    /// <summary>
    /// The most clients one stream has open at once. Each is a context and its resources in the
    /// host's renderer, and any guest process can open them: past this an OPEN is answered with a
    /// CLOSE, as if the renderer had dropped the client. (A guest's forwarder carries all of its GL
    /// programs over one stream.)
    /// </summary>
    public const int MaxClientsPerStream = 128;

    /// <summary>The most clients open at once over all streams.</summary>
    public const int MaxClients = 256;

    sealed record Route(uint StreamId, Action<byte, uint, byte[]?> Send, Dictionary<uint, Client> Mine);

    sealed class Client(int id, IVtestClient? renderer)
    {
        public readonly int Id = id;
        public IVtestClient? Renderer = renderer;
    }

    readonly IVtestRenderer _renderer;
    readonly object _gate = new();
    readonly Dictionary<int, Route> _routes = [];
    int _nextId = 1;

    /// <summary>A host over <paramref name="renderer"/>.</summary>
    public VtestStreamHost(IVtestRenderer renderer) => _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));

    /// <summary>Counters.</summary>
    public VtestStats Stats { get; } = new();

    void Reply(int rid, byte[] bytes)
    {
        Route? r;
        lock (_gate) _routes.TryGetValue(rid, out r);
        r?.Send(VtestMux.Data, r.StreamId, bytes);
    }

    void Dropped(int rid, string why)
    {
        Route? r;
        lock (_gate)
        {
            if (!_routes.Remove(rid, out r)) return;
            r.Mine.Remove(r.StreamId);
            Stats.Clients--;
        }
        r.Send(VtestMux.Close, r.StreamId, null);
    }

    /// <summary>
    /// Serves one bridge until its stream ends (<paramref name="read"/> answers 0); its clients are
    /// closed then. Tells the bridge at once that the renderer is ready. Throws on a broken frame.
    /// <paramref name="send"/> takes whole messages in order and must not block;
    /// <paramref name="log"/> gets the bridge's LOG lines.
    /// </summary>
    public async Task ServeAsync(Func<Memory<byte>, ValueTask<int>> read, Action<byte[]> send, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(send);
        void Send(byte type, uint id, byte[]? payload) => send(VtestMux.Frame(type, id, payload));
        var mine = new Dictionary<uint, Client>();
        var deframer = new VtestDeframer();
        var buf = new byte[64 * 1024];
        lock (_gate) Stats.Streams++;
        Send(VtestMux.Ready, 0, null);
        try
        {
            for (;;)
            {
                byte[]? m;
                while ((m = deframer.Next()) is not null)
                {
                    uint id = BinaryPrimitives.ReadUInt32LittleEndian(m);
                    byte type = m[4];
                    ReadOnlyMemory<byte> payload = m.AsMemory(5);
                    Client? c;
                    lock (_gate) mine.TryGetValue(id, out c);
                    if (type == VtestMux.Open && c is null)
                    {
                        Client client;
                        lock (_gate)
                        {
                            if (mine.Count >= MaxClientsPerStream || Stats.Clients >= MaxClients)
                            {
                                Stats.Refused++;
                                Send(VtestMux.Close, id, null);
                                continue;
                            }
                            client = new Client(_nextId++, null);
                            mine[id] = client;
                            _routes[client.Id] = new Route(id, Send, mine);
                            Stats.Opened++;
                            Stats.Clients++;
                        }
                        client.Renderer = _renderer.Open(new VtestClientLink(client.Id, Reply, Dropped));
                    }
                    else if (type == VtestMux.Data && c?.Renderer is { } rc)
                    {
                        // Busy: read no more from the stream, so its credit stops the bridge.
                        ValueTask busy = rc.FeedAsync(payload);
                        if (!busy.IsCompletedSuccessfully) await busy.ConfigureAwait(false);
                    }
                    else if (type == VtestMux.Close && c is not null)
                    {
                        lock (_gate)
                        {
                            mine.Remove(id);
                            if (_routes.Remove(c.Id)) Stats.Clients--;
                        }
                        c.Renderer?.Close();
                    }
                    else if (type == VtestMux.Log)
                    {
                        log?.Invoke(Encoding.UTF8.GetString(payload.Span));
                    }
                }
                int n = await read(buf).ConfigureAwait(false);
                if (n <= 0) break;
                cancellationToken.ThrowIfCancellationRequested();
                deframer.Push(buf.AsSpan(0, n));
            }
        }
        finally
        {
            List<Client> left;
            lock (_gate)
            {
                Stats.Streams--;
                left = [.. mine.Values];
                foreach (Client c in left)
                    if (_routes.Remove(c.Id)) Stats.Clients--;
                mine.Clear();
            }
            foreach (Client c in left)
            {
                try
                {
                    c.Renderer?.Close();
                }
                catch (Exception)
                {
                }
            }
        }
    }
}

/// <summary>
/// The host side of guest GL (<see cref="Kernel.Gl"/>, gl.ts GlHost): vsock port 1019 served with
/// the host's renderer, and the guest's forwarder.
/// </summary>
public sealed class GlHost
{
    /// <summary>The vsock port the host's renderer listens on (gl.ts GL_PORT).</summary>
    public const uint Port = 1019;

    /// <summary>The guest's forwarder: a tool of the base's kwbox (gl.ts GL_FORWARDER).</summary>
    public const string Kwbox = "/usr/bin/kwbox";

    static readonly TimeSpan s_forwarderTimeout = TimeSpan.FromSeconds(120);
    static readonly TimeSpan s_linkTimeout = TimeSpan.FromSeconds(30);

    readonly Kernel _k;
    readonly GlOptions _options;
    readonly TaskCompletionSource _linked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    VsockListener? _listener;
    readonly HashSet<VsockConnection> _conns = [];

    /// <summary>The most stream links open at once.</summary>
    const int MaxLinks = 8;

    internal GlHost(Kernel k, GlOptions options)
    {
        _k = k;
        _options = options;
        Streams = new VtestStreamHost(options.Renderer);
    }

    /// <summary>The link's host: bridges and clients being served.</summary>
    public VtestStreamHost Streams { get; }

    /// <summary>Completes once a forwarder has linked and made its vtest socket ("ready: vtest clients on ...").</summary>
    public Task Linked => _linked.Task;

    /// <summary>Listens on port 1019 (the kernel's boot).</summary>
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
                // The forwarder multiplexes every GL client over one link: more than a few links is a
                // guest program holding them open (each may buffer a frame), refused.
                if (_conns.Count >= MaxLinks)
                {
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
        void Log(string s)
        {
            _k.Log($"[gl] {s}");
            if (s.StartsWith("ready: vtest clients on ", StringComparison.Ordinal)) _linked.TrySetResult();
        }
        try
        {
            await Streams.ServeAsync(m => conn.ReadAsync(m), b => _ = conn.Write(b), Log).ConfigureAwait(false);
            conn.Close();
        }
        catch (Exception e)
        {
            if (_k.Result is null) _k.Log($"[host] gl: the forwarder's link broke: {e.Message}");
            conn.Reset();
        }
        finally
        {
            lock (_conns) _conns.Remove(conn);
        }
    }

    /// <summary>
    /// Runs the guest's forwarder as root (it exits at once, in the background or because one
    /// runs, as after a restore) and waits until it has linked; throws why it did not.
    /// </summary>
    public async Task StartForwarderAsync(CancellationToken cancellationToken = default)
    {
        GuestExecResult r;
        try
        {
            r = await _k.ExecAsync(Kwbox, ["vtest", "bridge", "--link", $"vsock:2:{Port}", "--daemon"],
                new GuestExecOptions { User = "root", WorkingDirectory = "/", Timeout = s_forwarderTimeout, ConnectTimeout = s_forwarderTimeout }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new InvalidOperationException($"cannot start the guest's forwarder: {e.Message}", e);
        }
        if (r.Status != 0)
            throw new InvalidOperationException($"the guest's forwarder failed: {(r.Stderr.Trim() is { Length: > 0 } err ? err : $"exit {r.Status}")}");
        try
        {
            await Linked.WaitAsync(s_linkTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException($"the guest's forwarder did not link within {s_linkTimeout.TotalSeconds} s");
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
