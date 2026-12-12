using System.Buffers.Binary;
using System.Text;
using Computerwelt.Emulation.Bash;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

/// <summary>Distro images (distro.ts): the probe, the identity, the header, read-only, the snapshot stamp; and, opt-in, Debian booted.</summary>
public class DistroTests(ITestOutputHelper output)
{
    /// <summary>A minimal erofs image: the superblock's magic, uuid and volume name, and a KWDISTRO header at 0.</summary>
    static byte[] Erofs(string label = "kwroot", bool header = true, int size = 8192)
    {
        byte[] b = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1024), 0xe0f5e1e2);
        for (int i = 0; i < 16; i++) b[1024 + 48 + i] = (byte)(0xa0 + i);
        Encoding.ASCII.GetBytes(label).CopyTo(b, 1024 + 64);
        if (header)
        {
            "KWDISTRO"u8.CopyTo(b);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), 128);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16), (ulong)size);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24), 4096);
            "debian"u8.CopyTo(b.AsSpan(32));
            "debian-13.7-test"u8.CopyTo(b.AsSpan(64));
        }
        return b;
    }

    [Fact]
    public void Hash53_MatchesTheNodeHost()
    {
        // Values from distro.ts hash53 run under Node: the identity has to be the same in both hosts.
        Assert.Equal("0bdcb81aee8d83", DistroDisk.Hash53([]));
        Assert.Equal("19fc931a179eae", DistroDisk.Hash53("kwroot"u8));
        Assert.Equal("0252a8aefe8c8a", DistroDisk.Hash53([.. Enumerable.Range(0, 256).Select(i => (byte)i)]));
    }

    [Fact]
    public void Open_ReadsTheFileSystemAndTheHeader()
    {
        byte[] image = Erofs();
        DistroDisk d = DistroDisk.Open(new MemoryDisk(image), "test.erofs");

        Assert.Equal("erofs", d.Info.FileSystem);
        Assert.Equal("kwroot", d.Info.Label);
        Assert.Equal("a0a1a2a3a4a5a6a7a8a9aaabacadaeaf", d.Info.Uuid);
        Assert.Equal("debian", d.Info.Distro);
        Assert.Equal("debian-13.7-test", d.Info.Image);
        Assert.Equal($"distro erofs size=8192 uuid=a0a1a2a3a4a5a6a7a8a9aaabacadaeaf label=kwroot head={DistroDisk.Hash53(image)}", d.Info.Identity);
        Assert.Same(d, DistroDisk.Open(d));
    }

    [Fact]
    public void Open_ReadsExt4()
    {
        byte[] b = new byte[4096];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1024 + 0x38), 0xef53);
        Encoding.ASCII.GetBytes("kwroot").CopyTo(b, 1024 + 0x78);
        DistroDisk d = DistroDisk.Open(new MemoryDisk(b));
        Assert.Equal("ext4", d.Info.FileSystem);
        Assert.Null(d.Info.Distro);
    }

    [Fact]
    public void Open_RefusesWhatIsNotAnImage()
    {
        Assert.Throws<ArgumentException>(() => DistroDisk.Open(new MemoryDisk(new byte[8192])));
        Assert.Throws<ArgumentException>(() => DistroDisk.Open(new MemoryDisk(Erofs()), sha256: "ABC"));
    }

    [Fact]
    public void Open_WarnsAboutAnotherLabel()
    {
        var log = new List<string>();
        DistroDisk.Open(new MemoryDisk(Erofs(label: "other")), "x", log: log.Add);
        Assert.Contains(log, l => l.Contains("\"other\""));
    }

    [Fact]
    public void ReadHeader_RefusesAnotherSize()
    {
        Assert.Null(DistroDisk.ReadHeader(Erofs(), 4096));
        Assert.NotNull(DistroDisk.ReadHeader(Erofs(), 8192));
        Assert.Null(DistroDisk.ReadHeader(Erofs(header: false)));
    }

    [Fact]
    public void Disk_IsReadOnly()
    {
        DistroDisk d = DistroDisk.Open(new MemoryDisk(Erofs()));
        Assert.True(d.ReadOnly);
        Assert.Throws<InvalidOperationException>(() => d.Write(0, new byte[4]));
        byte[] head = new byte[8];
        d.Read(0, head);
        Assert.Equal("KWDISTRO"u8.ToArray(), head);
    }

    [Fact]
    public void SnapshotState_IsStampedWithTheSha256()
    {
        string sha = new('a', 64);
        DiskSnapshotState s = DistroDisk.Open(new MemoryDisk(Erofs()), "test", sha).SnapshotState();
        Assert.Equal(0, s.Gen);
        Assert.Equal("sha256=" + sha, s.Stamp);
        Assert.StartsWith("distro erofs", s.Identity);
    }

    [Fact]
    public void Builder_PutsTheDistroFirst()
    {
        var image = DistroDisk.Open(new MemoryDisk(Erofs()));
        var data = new MemoryDisk(new byte[4096]);
        // The order of the calls does not matter: the image is /dev/wda.
        LinuxSandboxBuilder b = LinuxSandbox.CreateBuilder().WithDisk(data).WithDistro(image);
        Assert.Throws<ArgumentNullException>(() => b.WithDistro((DistroDisk)null!));
        for (int i = 0; i < 14; i++) b.WithDisk(new MemoryDisk(new byte[512]));
        Assert.Throws<InvalidOperationException>(() => b.WithDisk(new MemoryDisk(new byte[512])));
    }

    [Fact]
    public void Images_ArePinned()
    {
        Assert.Same(DistroImages.Debian, DistroImages.Find("debian"));
        Assert.Null(DistroImages.Find("ubuntu"));
        Assert.All(DistroImages.Known, d => Assert.True(DistroDisk.IsSha256(d.Sha256)));
    }

    [Fact]
    public async Task Fetch_ChecksWhatItDownloads()
    {
        byte[] image = Erofs();
        string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(image));
        var good = new DistroImage("test", "test.erofs", image.Length, sha, "test-1", "Test");
        var bad  = good with { Sha256 = new string('0', 64) };
        string dir = Directory.CreateTempSubdirectory("distro-").FullName;
        try
        {
            using var http = new HttpClient(new Bytes(image));
            string path = await DistroImages.FetchAsync(good, dir, http, new Uri("http://images.test/"));
            Assert.Equal(image, File.ReadAllBytes(path));

            // A second fetch is served from the cache, by the sidecar, without a request.
            using var none = new HttpClient(new Bytes(null));
            Assert.Equal(path, await DistroImages.FetchAsync(good, dir, none, new Uri("http://images.test/")));

            await Assert.ThrowsAnyAsync<Exception>(() => DistroImages.FetchAsync(bad, dir, http, new Uri("http://images.test/")));
            Assert.DoesNotContain(Directory.GetFiles(dir), f => f.Contains(new string('0', 16)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    sealed class Bytes(byte[]? body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (body is null) throw new InvalidOperationException("no request expected");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    /// <summary>
    /// Debian 13 from the pinned release, booted (opt-in: COMPUTERWELT_DISTRO_TESTS=1, it downloads 78 MB;
    /// COMPUTERWELT_DISTRO_CACHE names where the image is kept between runs).
    /// </summary>
    [Fact]
    public async Task Debian_Boots()
    {
        if (Environment.GetEnvironmentVariable("COMPUTERWELT_DISTRO_TESTS") != "1") return;

        string cache = Environment.GetEnvironmentVariable("COMPUTERWELT_DISTRO_CACHE") is { Length: > 0 } c ? c : Path.Combine(Path.GetTempPath(), "computerwelt-distros");
        string path = await DistroImages.FetchAsync(DistroImages.Debian, cache);

        await using LinuxSandbox linux = LinuxSandbox.CreateBuilder()
            .WithDistro(path, DistroImages.Debian.Sha256)
            .WithMemory(1024)
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(output.WriteLine)
            .Build();
        await linux.StartAsync();

        ExecResult r = await linux.ExecAsync("grep PRETTY_NAME /etc/os-release; id -un; command -v apt-get");
        Assert.True(r.ExitCode == 0, r.Stderr.ToString());
        string o = r.Stdout.ToString();
        Assert.Contains("Debian GNU/Linux 13 (trixie)", o);
        Assert.Contains("/usr/bin/apt-get", o);

        // The system monitor reads Debian's /proc and df too: the root is the overlay over the image.
        SystemSample sample = await new SystemMonitor(linux).SampleAsync();
        Assert.Contains(sample.Disk.FileSystems, f => f.MountPoint == "/" && f.Size > 0);
        Assert.True(sample.Disk.BytesRead > 0, "nothing was read from the image");
        Assert.Contains(sample.Processes, p => p.Pid == 1);

        // A snapshot carries the image: a fork reads it again, and so does a restore given it by path.
        await linux.ExecAsync("echo kept > /tmp/kept");
        KernelSnapshot snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        foreach (LinuxSandboxBuilder b in new[] { LinuxSandbox.CreateBuilder().FromSnapshot(snap), LinuxSandbox.CreateBuilder().FromSnapshot(snap).WithDistro(path, DistroImages.Debian.Sha256) })
        {
            await using LinuxSandbox again = b.WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120) }).WithLog(output.WriteLine).Build();
            await again.StartAsync();
            ExecResult k = await again.ExecAsync("cat /tmp/kept; grep -c trixie /etc/os-release");
            Assert.True(k.ExitCode == 0, k.Stderr.ToString());
            Assert.StartsWith("kept", k.Stdout.ToString());
        }
    }
}
