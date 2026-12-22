using System.Diagnostics;
using System.Reflection;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// Host code runs for the guest: command handlers, a mount's file system. Disposing the machine waits for
/// what still runs, so that a host may free what that code uses, but not for ever, and not for itself.
/// </summary>
public class DisposeTests
{
    static LinuxSandboxBuilder Small() => LinuxSandbox.CreateBuilder().WithMemory(96).WithLog(_ => { })
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120) });

    /// <summary>A file system whose next call, once armed, takes half a second.</summary>
    public class SlowFileSystem : DispatchProxy
    {
        IFileSystem _inner = null!;
        int _armed;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Left;

        public static (IFileSystem Fs, SlowFileSystem Slow) Over(IFileSystem inner)
        {
            IFileSystem fs = Create<IFileSystem, SlowFileSystem>();
            var slow = (SlowFileSystem)(object)fs;
            slow._inner = inner;
            return (fs, slow);
        }

        public void Arm() => Volatile.Write(ref _armed, 1);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return method!.Invoke(_inner, args);
            Entered.TrySetResult();
            Thread.Sleep(500);
            object? result = method!.Invoke(_inner, args);
            Left = true;
            return result;
        }
    }

    [Fact]
    public async Task DisposeAsync_WaitsForTheHandlersAndRequestsInFlight()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ended = false;
        (IFileSystem fs, SlowFileSystem slow) = SlowFileSystem.Over(new InMemoryFileSystem());
        LinuxSandbox linux = Small()
            .WithCommand("work", async c =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, c.CancellationToken);
                }
                finally
                {
                    await Task.Delay(500, CancellationToken.None); // what it has to put away
                    Volatile.Write(ref ended, true);
                }
                return 0;
            })
            .WithMount("/mnt/slow", fs)
            .Build();
        await linux.StartAsync();
        Task<ExecResult> exec = linux.ExecAsync("work").AsTask();
        await started.Task.WaitAsync(TimeSpan.FromMinutes(1));
        slow.Arm();
        Task<ExecResult> read = linux.ExecAsync("ls /mnt/slow/nothing").AsTask();
        await slow.Entered.Task.WaitAsync(TimeSpan.FromMinutes(1));

        await linux.DisposeAsync();
        Assert.True(Volatile.Read(ref ended), "the handler was still running");
        Assert.True(slow.Left, "the mount's file system was still being asked");
        await Assert.ThrowsAnyAsync<Exception>(() => exec);
        await Assert.ThrowsAnyAsync<Exception>(() => read);
    }

    /// <summary>What does not end is left after a while, and said; nothing starts once the wait began.</summary>
    [Fact]
    public async Task TheWait_IsBounded_AndTakesNoMoreWork()
    {
        var work = new HostWork();
        var release = new TaskCompletionSource();
        Assert.True(work.TryRun(() => release.Task, out Task stuck));
        Assert.True(work.TryRun(() => Task.Delay(50), out _));
        Assert.Equal(1, await work.CloseAsync(TimeSpan.FromMilliseconds(300)));
        Assert.False(stuck.IsCompleted);
        Assert.False(work.TryRun(() => throw new InvalidOperationException("ran"), out _));
        release.SetResult();
        Assert.Equal(0, await work.CloseAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>A handler may end the machine it runs for: its own end is not waited for, nor is another's that does the same.</summary>
    [Fact]
    public async Task AHandler_MayDisposeItsSandbox()
    {
        LinuxSandbox linux = null!;
        var both = new Barrier(2);
        var took = new TaskCompletionSource<TimeSpan>[] { new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously) };
        linux = Small().WithCommand("end", async c =>
        {
            int i = int.Parse(c.Arguments[0], System.Globalization.CultureInfo.InvariantCulture);
            await Task.Run(() => both.SignalAndWait(TimeSpan.FromMinutes(1)));
            long t = Stopwatch.GetTimestamp();
            await linux.DisposeAsync();
            took[i].SetResult(Stopwatch.GetElapsedTime(t));
            return 0;
        }).Build();
        await linux.StartAsync();
        Task<ExecResult> exec = linux.ExecAsync("end 0 & end 1; wait").AsTask();
        foreach (TaskCompletionSource<TimeSpan> t in took)
            Assert.InRange(await t.Task.WaitAsync(TimeSpan.FromMinutes(1)), TimeSpan.Zero, TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<Exception>(() => exec);
    }
}
