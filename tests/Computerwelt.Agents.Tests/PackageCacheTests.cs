using System.Net;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents.Tests;

public sealed class PackageCacheTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "cw-agent-cache-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(answer(request));
        }
    }

    static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public void Reads_sha256_and_subresource_integrity()
    {
        byte[] bytes = "hello"u8.ToArray();
        ExpectedHash a = ExpectedHash.Sha256(Convert.ToHexString(SHA256.HashData(bytes)));
        ExpectedHash b = ExpectedHash.FromIntegrity("sha512-" + Convert.ToBase64String(SHA512.HashData(bytes)));
        Assert.Equal("sha256", a.Algorithm);
        Assert.Equal("sha512", b.Algorithm);
        Assert.Equal(SHA512.HashData(bytes), b.Value);
        Assert.ThrowsAny<Exception>(() => ExpectedHash.FromIntegrity("md5-AAAA"));
    }

    [Fact]
    public async Task Downloads_once_and_verifies()
    {
        var server = new Server(_ => Ok("payload"));
        using var cache = new AgentPackageCache(_dir, new HttpClient(server));
        ExpectedHash hash = ExpectedHash.Sha256(Convert.ToHexString(SHA256.HashData("payload"u8)));
        string first = await cache.DownloadAsync("https://example.com/a/tool.tgz", hash, default);
        string again = await cache.DownloadAsync("https://example.com/a/tool.tgz", hash, default);
        Assert.Equal(first, again);
        Assert.Equal(1, server.Requests);
        Assert.Equal("payload", await File.ReadAllTextAsync(first));
    }

    [Fact]
    public async Task Discards_a_download_whose_hash_differs()
    {
        using var cache = new AgentPackageCache(_dir, new HttpClient(new Server(_ => Ok("tampered"))));
        ExpectedHash hash = ExpectedHash.Sha256(Convert.ToHexString(SHA256.HashData("payload"u8)));
        await Assert.ThrowsAsync<AgentInstallException>(() => cache.DownloadAsync("https://example.com/tool.tgz", hash, default));
        Assert.Empty(Directory.Exists(Path.Combine(_dir, "downloads")) ? Directory.GetFiles(Path.Combine(_dir, "downloads"), "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task Refuses_plain_http_and_misses_when_offline()
    {
        var server = new Server(_ => Ok("x"));
        ExpectedHash hash = ExpectedHash.Sha256(new string('0', 64));
        using var cache = new AgentPackageCache(_dir, new HttpClient(server));
        await Assert.ThrowsAsync<AgentInstallException>(() => cache.DownloadAsync("http://example.com/tool.tgz", hash, default));
        using var offline = new AgentPackageCache(_dir, new HttpClient(server)) { Offline = true };
        await Assert.ThrowsAsync<AgentInstallException>(() => offline.DownloadAsync("https://example.com/tool.tgz", hash, default));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task A_moving_document_falls_back_to_the_last_copy_when_the_network_fails()
    {
        bool up = true;
        var server = new Server(_ => up ? Ok("1.2.3") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var cache = new AgentPackageCache(_dir, new HttpClient(server));
        Assert.Equal("1.2.3", await cache.GetTextAsync("https://example.com/latest", "t-latest.txt", immutable: false, default));
        up = false;
        Assert.Equal("1.2.3", await cache.GetTextAsync("https://example.com/latest", "t-latest.txt", immutable: false, default));
    }

    [Fact]
    public async Task A_layer_survives_the_round_trip_with_modes_and_links()
    {
        using var cache = new AgentPackageCache(_dir, new HttpClient(new Server(_ => Ok(""))));
        var layer = PackageArchive.NewLayer();
        await PackageArchive.WriteTextAsync(layer, "/opt/computerwelt/t/1/bin/t", "#!/bin/sh\necho t\n", 0b111_101_101, default);
        await PackageArchive.LinkAsync(layer, "/opt/computerwelt/t/1/bin/t", "/usr/local/bin/t", default);
        await cache.SaveLayerAsync("t-1", layer, default);
        Assert.True(cache.HasLayer("t-1"));

        IFileSystem? loaded = await cache.TryLoadLayerAsync("t-1", default);
        Assert.NotNull(loaded);
        Assert.Equal("#!/bin/sh\necho t\n", Encoding.UTF8.GetString(await loaded.ReadFileAsync(VPath.Parse("/opt/computerwelt/t/1/bin/t"))));
        Assert.Equal(0b111_101_101, (await loaded.StatAsync(VPath.Parse("/opt/computerwelt/t/1/bin/t"))).Mode & 0xFFF);
        Assert.Equal("/opt/computerwelt/t/1/bin/t", await loaded.ReadSymlinkAsync(VPath.Parse("/usr/local/bin/t")));
    }
}

public class WheelTests
{
    [Fact]
    public async Task Unpacks_a_wheel_as_pip_target_does()
    {
        var zip = new MemoryStream();
        using (var a = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text, int mode = 0)
            {
                System.IO.Compression.ZipArchiveEntry e = a.CreateEntry(name);
                if (mode != 0) e.ExternalAttributes = mode << 16;
                using var w = new StreamWriter(e.Open());
                w.Write(text);
            }
            Add("pkg/__init__.py", "x = 1\n");
            Add("pkg/_native.so", "elf", 0b111_101_101);
            Add("pkg-1.0.dist-info/METADATA", "Name: pkg\n");
            Add("pkg-1.0.data/purelib/extra.py", "y = 2\n");
            Add("pkg-1.0.data/scripts/tool", "#!/bin/sh\n");
            Add("../escape.py", "no\n");
        }
        zip.Position = 0;
        var fs = PackageArchive.NewLayer();
        int placed = await PackageArchive.ExtractWheelAsync(zip, fs, "/lib", default);

        Assert.Equal(4, placed);
        Assert.Equal("x = 1\n", System.Text.Encoding.UTF8.GetString(await fs.ReadFileAsync(VPath.Parse("/lib/pkg/__init__.py"))));
        Assert.True(await fs.ExistsAsync(VPath.Parse("/lib/extra.py")));
        Assert.True(await fs.ExistsAsync(VPath.Parse("/lib/pkg-1.0.dist-info/METADATA")));
        Assert.False(await fs.ExistsAsync(VPath.Parse("/lib/pkg-1.0.data")));
        Assert.False(await fs.ExistsAsync(VPath.Parse("/escape.py")));
        Assert.Equal(0b111_101_101, (await fs.StatAsync(VPath.Parse("/lib/pkg/_native.so"))).Mode & 0x1FF);
        Assert.Equal(0b110_100_100, (await fs.StatAsync(VPath.Parse("/lib/pkg/__init__.py"))).Mode & 0x1FF);
    }
}
