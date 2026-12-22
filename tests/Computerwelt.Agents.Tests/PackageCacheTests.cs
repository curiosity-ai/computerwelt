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

    /// <summary>A body of <paramref name="length"/> spaces without a declared length, counting what was taken of it.</summary>
    sealed class LongBody(long length) : HttpContent
    {
        public long Taken;
        protected override bool TryComputeLength(out long l) { l = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Body(this, length));
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => new Body(this, length).CopyToAsync(stream);

        sealed class Body(LongBody owner, long left) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = (int)Math.Min(count, left);
                buffer.AsSpan(offset, n).Fill((byte)' ');
                left -= n;
                owner.Taken += n;
                return n;
            }
        }
    }

    [Fact]
    public async Task A_version_document_larger_than_its_limit_is_refused_as_it_comes()
    {
        var body = new LongBody(200L << 20);
        using var cache = new AgentPackageCache(_dir, new HttpClient(new Server(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = body })));
        await Assert.ThrowsAsync<AgentInstallException>(() => cache.GetTextAsync("https://example.com/latest", "t.txt", immutable: false, default));
        Assert.InRange(body.Taken, 1, 40L << 20);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_download_larger_than_its_limit_is_refused_as_it_comes(bool declared)
    {
        var body = new LongBody(1 << 20);
        var server = new Server(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
            if (declared) r.Content.Headers.ContentLength = 1 << 20;
            return r;
        });
        using var cache = new AgentPackageCache(_dir, new HttpClient(server)) { MaxDownloadBytes = 256 << 10 };
        var e = await Assert.ThrowsAsync<AgentInstallException>(() => cache.DownloadAsync("https://example.com/tool.tgz", ExpectedHash.Sha256(new string('0', 64)), default));
        Assert.Contains("larger than", e.Message, StringComparison.Ordinal);
        Assert.InRange(body.Taken, 0, 512 << 10);
        Assert.Empty(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_cached_download_that_changed_is_fetched_again_not_used()
    {
        var server = new Server(_ => Ok("payload"));
        ExpectedHash hash = ExpectedHash.Sha256(Convert.ToHexString(SHA256.HashData("payload"u8)));
        using var cache = new AgentPackageCache(_dir, new HttpClient(server));
        string path = await cache.DownloadAsync("https://example.com/tool.tgz", hash, default);
        await File.WriteAllTextAsync(path, "changed");
        using (var offline = new AgentPackageCache(_dir, new HttpClient(server)) { Offline = true })
            await Assert.ThrowsAsync<AgentInstallException>(() => offline.DownloadAsync("https://example.com/tool.tgz", hash, default));
        Assert.Equal("payload", await File.ReadAllTextAsync(await cache.DownloadAsync("https://example.com/tool.tgz", hash, default)));
        Assert.Equal(2, server.Requests);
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
    public async Task A_member_that_claims_more_than_a_file_may_hold_is_refused_before_it_is_allocated()
    {
        var raw = new MemoryStream();
        using (var w = new System.Formats.Tar.TarWriter(raw, System.Formats.Tar.TarEntryFormat.Ustar, leaveOpen: true))
            w.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "package/f"));
        byte[] tar = raw.ToArray();
        "77777777777"u8.CopyTo(tar.AsSpan(124)); // 8 GiB
        tar.AsSpan(148, 8).Fill((byte)' ');
        int sum = 0;
        foreach (byte b in tar.AsSpan(0, 512)) sum += b;
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, 148);
        await Assert.ThrowsAsync<InvalidDataException>(() => PackageArchive.ExtractAsync(new MemoryStream(tar), PackageArchive.NewLayer(), p => "/" + p, default));

        var zip = new MemoryStream();
        using (var a = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(a.CreateEntry("pkg/f.py").Open());
            w.Write("x = 1");
        }
        byte[] bytes = zip.ToArray();
        int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), 0xFFFF_FFF0);
        await Assert.ThrowsAsync<InvalidDataException>(() => PackageArchive.ExtractWheelAsync(new MemoryStream(bytes), PackageArchive.NewLayer(), "/lib", default));
    }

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
