using System.Runtime.CompilerServices;

namespace Computerwelt.Unkernel.Tests;

/// <summary>A disposed machine is garbage: nothing the process keeps holds its memory.</summary>
public class LifetimeTests
{
    // Not inlined: no local of the caller's frame may still hold the sandbox.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<WeakReference> RunAndDisposeAsync()
    {
        LinuxSandbox linux = LinuxSandbox.CreateBuilder().WithMemory(96).WithLog(_ => { }).Build();
        // Enough work for kwemu to compile blocks: those land in the module's process-wide code cache.
        Assert.Equal(0, (await linux.ExecAsync("for i in 1 2 3 4 5; do ls -R /etc >/dev/null; done")).ExitCode);
        // The kernel, not the sandbox: the sandbox holds the kernel, and a root that kept the
        // kernel (its memory with it) would let the sandbox itself be collected.
        var kernel = new WeakReference(linux.Kernel ?? throw new InvalidOperationException("not booted"));
        await linux.DisposeAsync();
        return kernel;
    }

    [Fact]
    public async Task Disposed_sandboxes_do_not_accumulate_even_after_their_code_was_shared()
    {
        // The first machine fills the module's shared code; the later ones take it over. None
        // may be kept by it: each kept machine was its whole guest memory, for good. The most
        // recent one may still be held a while by what the runtime keeps per thread (pools, a
        // compile thread's last job), until the next machine replaces it, so it is not checked.
        WeakReference first = await Task.Run(RunAndDisposeAsync);
        WeakReference second = await Task.Run(RunAndDisposeAsync);
        await Task.Run(RunAndDisposeAsync);
        for (int i = 0; i < 50 && (first.IsAlive || second.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(200);
        }
        Assert.False(first.IsAlive, "the first sandbox's kernel is still reachable after it was disposed");
        Assert.False(second.IsAlive, "the second sandbox's kernel is still reachable after it was disposed");
    }
}
