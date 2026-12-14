// Port of the backend contract of js/core/net.ts (NetBackend, NetConnection,
// NetConnectionEvents, NetDatagramSocket, NetDatagramEvents).
//
// Threads. net.ts runs on one event loop, and every backend event arrives as a
// task of its own on it. Here a backend's events come from socket threads, so
// the stack runs on a NetLoop: a serial executor that whichever thread posts
// first drains (the kernel's, for a frame from the guest; a socket's, for
// bytes from the host). Every method of a backend is called on the loop, and
// every event a backend raises is posted to it, so a backend may raise events
// from any thread, and never sees them re-enter it.
using System.Net.Sockets;

namespace Computerwelt.Unkernel.Network;

/// <summary>A remote end as the guest's stack names it: an IPv4 dotted quad, or a host name (connect by name).</summary>
public readonly record struct NetEndpoint(string Host, int Port)
{
    /// <summary>
    /// Only the public internet may be reached here: the connection was allowed by the <c>*</c>
    /// wildcard of <see cref="NetworkOptions.AllowedHosts"/> alone, which names no host. A backend
    /// that resolves <see cref="Host"/> refuses an address in a private network (10/8, 172.16/12,
    /// 192.168/16, 100.64/10, fc00::/7) for it, as <see cref="DirectBackend"/> does; addresses of
    /// this host, link-local and reserved space are refused for every name either way.
    /// </summary>
    public bool PublicOnly { get; init; }

    /// <inheritdoc/>
    public override string ToString() => Host + ":" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Events a backend reports for one TCP connection. Any thread; each at most once where it says so.</summary>
public interface INetConnectionEvents
{
    /// <summary>The connection is up.</summary>
    void OnConnect();

    /// <summary>Bytes from the remote end; the backend gives up the memory (it is not reused).</summary>
    void OnData(ReadOnlyMemory<byte> data);

    /// <summary>The remote side half-closed (no more data).</summary>
    void OnEnd();

    /// <summary>Data written earlier has been sent: <see cref="INetConnection.Buffered"/> went down.</summary>
    void OnDrain();

    /// <summary>Called once, last; null for a clean close. A refused connect is a <see cref="SocketException"/> (ConnectionRefused).</summary>
    void OnClose(Exception? error);
}

/// <summary>The host side of one TCP connection. Called on the stack's loop.</summary>
public interface INetConnection
{
    /// <summary>Bytes from the guest; the memory stays valid (the backend may keep it).</summary>
    void Write(ReadOnlyMemory<byte> data);

    /// <summary>Half-close (the guest sent FIN).</summary>
    void End();

    /// <summary>Abort; no events follow.</summary>
    void Destroy();

    /// <summary>Stop delivering <see cref="INetConnectionEvents.OnData"/> until <see cref="Resume"/>.</summary>
    void Pause();

    /// <summary>Deliver data again.</summary>
    void Resume();

    /// <summary>Bytes written but not yet sent.</summary>
    long Buffered { get; }
}

/// <summary>Events a backend reports for one UDP flow. Any thread.</summary>
public interface INetDatagramEvents
{
    /// <summary>One datagram from the flow's remote address and port; the backend gives up the memory.</summary>
    void OnMessage(ReadOnlyMemory<byte> data);

    /// <summary>
    /// Called once, last (possibly during <see cref="INetBackend.Udp"/>); the flow is gone. A
    /// <see cref="SocketException"/> with ConnectionRefused (the remote port is closed) reaches
    /// the guest as ICMP port unreachable.
    /// </summary>
    void OnClose(Exception? error);
}

/// <summary>The host side of one UDP flow: datagrams to and from one remote address and port.</summary>
public interface INetDatagramSocket
{
    /// <summary>Send one datagram; the memory stays valid (the backend may keep it).</summary>
    void Send(ReadOnlyMemory<byte> data);

    /// <summary>Drop the flow; no events follow.</summary>
    void Close();
}

/// <summary>
/// Transport for the guest's TCP connections, UDP flows and DNS lookups
/// (js/core/net.ts NetBackend). Every method is called on the stack's
/// <see cref="NetLoop"/>; events may be raised from any thread.
/// </summary>
/// <remarks>
/// A backend is what reaches the network, so it never decides what may be
/// reached: the stack puts the policy (<see cref="NetworkOptions"/>) in front
/// of whichever backend carries the traffic.
/// </remarks>
public interface INetBackend
{
    /// <summary>Opens a TCP connection; its events report how it goes.</summary>
    INetConnection Connect(NetEndpoint remote, INetConnectionEvents events);

    /// <summary>
    /// Opens a UDP flow, or returns null when this backend carries no UDP (the guest then
    /// gets ICMP port unreachable).
    /// </summary>
    INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events);

    /// <summary>
    /// The IPv4 addresses of <paramref name="name"/> (dotted quads). A name that does not
    /// exist throws <see cref="SocketException"/> with HostNotFound (NXDOMAIN to the guest) or
    /// NoData; anything else is SERVFAIL.
    /// </summary>
    Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken);

    /// <summary>Drops every connection and flow.</summary>
    void Close();
}

/// <summary>
/// A serial executor: work posted from any thread runs one item at a time, in
/// order, on whichever thread found the loop idle (net.ts's event loop).
/// </summary>
public sealed class NetLoop
{
    /// <summary>Items one drain runs before it hands the rest to the thread pool (so no poster is held for long).</summary>
    const int Budget = 1024;

    readonly object _lock = new();
    readonly Queue<(Action<object?> Fn, object? State)> _queue = new();
    readonly Action<string> _log;
    bool _draining;

    [ThreadStatic] static NetLoop? t_current;

    internal NetLoop(Action<string> log) => _log = log;

    /// <summary>Whether this thread is running the loop now.</summary>
    public bool IsCurrent => t_current == this;

    /// <summary>Runs <paramref name="action"/> on the loop, after what was posted before it.</summary>
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Post(static s => ((Action)s!)(), action);
    }

    /// <summary>Runs <paramref name="fn"/> with <paramref name="state"/> on the loop, after what was posted before it.</summary>
    public void Post(Action<object?> fn, object? state)
    {
        lock (_lock)
        {
            _queue.Enqueue((fn, state));
            if (_draining) return;
            _draining = true;
        }
        // Inside another loop's drain (a stack calling a stack): not nested.
        if (t_current is not null) ThreadPool.UnsafeQueueUserWorkItem(static l => l.Drain(), this, preferLocal: false);
        else Drain();
    }

    void Drain()
    {
        t_current = this;
        try
        {
            for (int n = 0; ; n++)
            {
                (Action<object?> Fn, object? State) w;
                lock (_lock)
                {
                    if (_queue.Count == 0)
                    {
                        _draining = false;
                        return;
                    }
                    if (n >= Budget)
                    {
                        // Still draining: the pool continues, nobody else starts.
                        ThreadPool.UnsafeQueueUserWorkItem(static l => l.Drain(), this, preferLocal: false);
                        return;
                    }
                    w = _queue.Dequeue();
                }
                try
                {
                    w.Fn(w.State);
                }
                catch (Exception e)
                {
                    _log("[net] " + e.GetType().Name + ": " + e.Message);
                }
            }
        }
        finally
        {
            t_current = null;
        }
    }
}

/// <summary>
/// A backend the host supplied (<see cref="NetworkOptions.Backend"/>): the stack destroys
/// the connections and flows it opened, but does not close the backend itself, which the
/// host owns and which machines forked from one snapshot share.
/// </summary>
internal sealed class HostOwnedBackend(INetBackend inner) : INetBackend
{
    public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events) => inner.Connect(remote, events);

    public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events) => inner.Udp(remote, events);

    public Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken) => inner.LookupAsync(name, cancellationToken);

    public void Close()
    {
    }
}
