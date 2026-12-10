// How a kernel stack's thread sleeps until another wakes it (Kernel.cs:
// KernelStack, StackThread). Every task switch is one wake-up and one sleep.
//
// A Monitor (or any of .NET's events and semaphores, which are built on one)
// signals while holding a lock that the woken thread takes again on waking.
// A switch pins the woken thread to the waker's CPU (KernelAffinity), so the
// woken thread preempts the waker inside that lock, finds it held, and
// yields back: two or three context switches per task switch where one
// would do, a third of a kernel thread's time in an exec-heavy run. On Linux
// a gate is an eventfd instead: the wake is a write and the sleep a read,
// with no lock between them. Elsewhere it is a Monitor.
using System.Runtime.InteropServices;

namespace Computerwelt.Unkernel;

internal sealed class ThreadGate : IDisposable
{
    [DllImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    static extern int EventFd(uint initval, int flags);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    static extern nint Read(int fd, ref ulong value, nint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    static extern nint Write(int fd, ref ulong value, nint count);

    [DllImport("libc", EntryPoint = "close")]
    static extern int Close(int fd);

    const int EfdCloexec = 0x80000; // O_CLOEXEC
    const int Eintr = 4;

    static readonly bool s_eventFd = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("UNKERNEL_EVENTFD") != "0";

    int _fd = -1;
    readonly object _lock = new();
    bool _set, _sleeping;

    public ThreadGate()
    {
        if (!s_eventFd) return;
        try
        {
            _fd = EventFd(0, EfdCloexec);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _fd = -1;
        }
    }

    /// <summary>
    /// Sleeps until <see cref="Set"/> was called since the last return (at
    /// once if it was). A caller that needs more than "something happened"
    /// checks its own state and waits again.
    /// </summary>
    public void Wait()
    {
        if (_fd >= 0)
        {
            ulong value = 0;
            while (Read(_fd, ref value, sizeof(ulong)) < 0)
            {
                if (Marshal.GetLastPInvokeError() != Eintr) throw new InvalidOperationException($"eventfd read failed: errno {Marshal.GetLastPInvokeError()}");
            }
            return;
        }
        lock (_lock)
        {
            while (!_set)
            {
                _sleeping = true;
                Monitor.Wait(_lock);
            }
            _sleeping = false;
            _set = false;
        }
    }

    /// <summary>Wakes the thread in <see cref="Wait"/>, or its next call of it.</summary>
    public void Set()
    {
        if (_fd >= 0)
        {
            ulong one = 1;
            while (Write(_fd, ref one, sizeof(ulong)) < 0)
            {
                if (Marshal.GetLastPInvokeError() != Eintr) throw new InvalidOperationException($"eventfd write failed: errno {Marshal.GetLastPInvokeError()}");
            }
            return;
        }
        lock (_lock)
        {
            _set = true;
            if (_sleeping) Monitor.Pulse(_lock);
        }
    }

    /// <summary>Closes the eventfd; only once nothing waits on the gate or sets it.</summary>
    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0) Close(fd);
    }
}
