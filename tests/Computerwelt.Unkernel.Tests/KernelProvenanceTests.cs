using System.Diagnostics;

namespace Computerwelt.Unkernel.Tests;

/// <summary>Tests that start builds, run after the parallel ones: a guest booting beside them can miss its drivers' deadlines.</summary>
[CollectionDefinition("Builds", DisableParallelization = true)]
public sealed class BuildsCollection;

/// <summary>What the build embeds: with UnkernelCommittedRequired, as the release pipeline sets it, only the kernel this repository pins.</summary>
[Collection("Builds")]
public sealed class KernelProvenanceTests
{
    static string Root
    {
        get
        {
            string? d = AppContext.BaseDirectory;
            while (d is not null && !File.Exists(Path.Combine(d, "Computerwelt.slnx"))) d = Path.GetDirectoryName(d);
            return d ?? throw new InvalidOperationException("not in the repository");
        }
    }

    static async Task<(int Code, string Output)> ResolveAsync(params string[] properties)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Root };
        foreach (string a in (string[])["msbuild", "src/Computerwelt.Unkernel/Computerwelt.Unkernel.csproj", "-t:ResolveUnkernelWasm", "-nologo", "-nodeReuse:false", .. properties.Select(p => "-p:" + p)])
            start.ArgumentList.Add(a);
        using Process p = Process.Start(start)!;
        Task<string> output = p.StandardOutput.ReadToEndAsync(), error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await output + await error);
    }

    [Fact]
    public async Task A_kernel_other_than_the_pinned_one_is_refused_when_the_committed_one_is_required()
    {
        string other = Path.Combine(Path.GetTempPath(), "other-" + Guid.NewGuid().ToString("N") + ".wasm");
        await File.WriteAllTextAsync(other, "not the kernel");
        try
        {
            (int code, string output) = await ResolveAsync("UnkernelCommittedRequired=true", "UnkernelWasm=" + other);
            Assert.NotEqual(0, code);
            Assert.Contains("SHA-256", output, StringComparison.Ordinal);

            // A developer may still build with one of their own, and the committed one passes.
            Assert.Equal(0, (await ResolveAsync("UnkernelWasm=" + other)).Code);
            string committed = Path.Combine(Root, "kernel", "unkernel.wasm");
            Assert.Equal(0, (await ResolveAsync("UnkernelCommittedRequired=true", "UnkernelWasm=" + committed)).Code);
        }
        finally
        {
            File.Delete(other);
        }
    }
}
