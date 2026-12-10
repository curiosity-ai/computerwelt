// The console of js/core/kernel.ts (input chunks, the window size) and its
// output: hvc0, through WASI fd_read/fd_write and IRQ 1.
using System.Text;

namespace Computerwelt.Unkernel;

/// <summary>Receives console output (hvc0) as the kernel writes it.</summary>
public delegate void ConsoleOutputHandler(ReadOnlySpan<byte> bytes);

/// <summary>The kernel's console: input queued for hvc0, output to the host.</summary>
public sealed class KernelConsole
{
    readonly Kernel _k;
    readonly Queue<byte[]> _input = new();
    int _inputOffset;
    int _queued;

    internal KernelConsole(Kernel k) => _k = k;

    /// <summary>rows &lt;&lt; 16 | cols; 0 = unknown.</summary>
    internal int Size;

    /// <summary>Console output, on the kernel's thread. Handlers must not block.</summary>
    public event ConsoleOutputHandler? Output;

    internal void Emit(ReadOnlySpan<byte> bytes) => Output?.Invoke(bytes);

    /// <summary>Bytes waiting for the guest to read.</summary>
    internal int InputQueued => Volatile.Read(ref _queued);

    /// <summary>Feeds console input, as typed on the terminal.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_input)
        {
            _input.Enqueue(data.ToArray());
            _queued += data.Length;
        }
        _k.RaiseIrq(Kernel.IrqConsole);
    }

    /// <summary>Feeds console input (UTF-8).</summary>
    public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Sets the console window size; the guest's foreground process gets
    /// SIGWINCH on the next input poll.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        int size = (Math.Min(rows, 0xffff) << 16) | Math.Min(cols, 0xffff);
        if (cols <= 0 || rows <= 0 || size == Size) return;
        Size = size;
        _k.RaiseIrq(Kernel.IrqConsole);
    }

    /// <summary>Console input the guest has not read yet (a snapshot keeps it).</summary>
    internal byte[] PendingInput()
    {
        lock (_input)
        {
            var all = new byte[_queued];
            int n = 0;
            bool first = true;
            foreach (byte[] chunk in _input)
            {
                ReadOnlySpan<byte> c = first ? chunk.AsSpan(_inputOffset) : chunk;
                c.CopyTo(all.AsSpan(n));
                n += c.Length;
                first = false;
            }
            return all;
        }
    }

    internal int ReadInput(Span<byte> dst)
    {
        int n = 0;
        lock (_input)
        {
            while (n < dst.Length && _input.Count > 0)
            {
                byte[] head = _input.Peek();
                int take = Math.Min(dst.Length - n, head.Length - _inputOffset);
                head.AsSpan(_inputOffset, take).CopyTo(dst[n..]);
                n += take;
                _inputOffset += take;
                if (_inputOffset >= head.Length)
                {
                    _input.Dequeue();
                    _inputOffset = 0;
                }
            }
            _queued -= n;
        }
        return n;
    }
}
