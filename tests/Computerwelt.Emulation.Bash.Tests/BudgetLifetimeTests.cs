using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>A run's budget bounds that run, not what the host does with the session afterwards.</summary>
public sealed class BudgetLifetimeTests
{
    [Fact]
    public async Task A_host_sets_a_variable_after_a_run_whose_time_is_over()
    {
        var bash = Bash.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromMilliseconds(500), MaxMemory = 1_000_000 })
            .Build();

        Assert.Equal("ok\n", (await bash.ExecAsync("echo ok")).Stdout.ToString());
        await Task.Delay(TimeSpan.FromMilliseconds(700));

        // Larger than the run could hold: the host's own value is the host's to choose.
        bash.SetEnvironmentVariable("SEED", new string('x', 2_000_000));

        Assert.Equal(2_000_000, bash.GetVariable("SEED")!.Length);
    }
}
