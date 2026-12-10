// Port of the kwnet part of js/core/kernel.ts (NetDevice, receiveFrame and
// the wasm_driver_net_* imports): the kernel's end of the guest's network
// interface (drivers/net/kwnet.c), a frame pipe through four imports that
// never suspend. The driver claims checksum offload and TSO, so a frame from
// the guest may carry a 64 KiB TCP segment and no checksums; frames to it
// are marked CHECKSUM_UNNECESSARY.
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel.Network;

internal sealed class NetDevice(Kernel k, NetworkOptions? options)
{
    readonly Queue<byte[]> _rx = new();
    NetStack? _stack;
    bool _closed;

    /// <summary>The stack, once the guest's driver started (null without a network).</summary>
    public NetStack? Stack => _stack;

    static long Ptr(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    /// <summary>Queues a frame for the guest and raises the IRQ (Kernel.receiveFrame).</summary>
    void Deliver(byte[] frame)
    {
        lock (_rx)
        {
            if (_closed) return;
            _rx.Enqueue(frame);
        }
        k.RaiseIrq(Kernel.IrqNet);
    }

    public void Register(HostImports imports)
    {
        const string U = "unkernel";
        imports.Add(U, "wasm_driver_net_init", (a, r) =>
        {
            // Without a network the driver registers no device: the guest has no interface.
            if (options is null)
            {
                r[0] = new Value(-1L);
                return;
            }
            _stack ??= new NetStack(options, Deliver, k.Log);
            _stack.Mac.CopyTo(k.Memory.Span(Ptr(a[0]), 6));
            r[0] = new Value(0L);
        });
        imports.Add(U, "wasm_driver_net_send", (a, r) =>
        {
            long len = Ptr(a[1]);
            if (_stack is not null && len > 0) _stack.Send(k.Memory.Span(Ptr(a[0]), (int)len).ToArray());
            r[0] = new Value(len);
        });
        imports.Add(U, "wasm_driver_net_rx_len", (_, r) =>
        {
            lock (_rx) r[0] = new Value(_rx.TryPeek(out byte[]? f) ? (long)f.Length : 0L);
        });
        imports.Add(U, "wasm_driver_net_recv", (a, r) =>
        {
            long buf = Ptr(a[0]);
            long max = Ptr(a[1]);
            byte[]? f;
            lock (_rx)
            {
                if (!_rx.TryDequeue(out f))
                {
                    r[0] = new Value(0L);
                    return;
                }
            }
            if (buf != 0)
            {
                int n = (int)Math.Min(f.Length, max);
                f.AsSpan(0, n).CopyTo(k.Memory.Span(buf, n));
            }
            r[0] = new Value((long)f.Length);
        });
    }

    /// <summary>The kernel exited: drop what is queued, reset every connection, close the backend.</summary>
    public void Close()
    {
        lock (_rx)
        {
            _closed = true;
            _rx.Clear();
        }
        _stack?.Close();
    }
}
