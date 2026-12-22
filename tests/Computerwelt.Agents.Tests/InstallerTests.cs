using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents.Tests;

/// <summary>What the installers do with what their publishers' services answer, from a server in this process.</summary>
public sealed class InstallerTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "cw-agent-install-" + Guid.NewGuid().ToString("N")[..8]);
    readonly Dictionary<string, byte[]> _site = new(StringComparer.Ordinal);
    readonly List<string> _asked = [];

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    sealed class Site(InstallerTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            lock (test._asked) test._asked.Add(url);
            return Task.FromResult(test._site.TryGetValue(url, out byte[]? body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    AgentPackageCache Cache() => new(Path.Combine(_dir, "agents"), new HttpClient(new Site(this)));

    AgentInstallContext Context(AgentPackageCache cache, string configDigest = "sha256:0000000000000000000000000000000000000000000000000000000000000000") => new()
    {
        Cache = cache,
        Image = new ContainerImage(new ImageStore(Path.Combine(_dir, "images")), ImageReference.Parse("example.test/a"), configDigest, configDigest, new ImageConfig(), []),
        Libc = Libc.Gnu,
        StartBuilder = (_, _, _) => throw new InvalidOperationException("no container here"),
    };

    void Add(string url, string text) => _site[url] = Encoding.UTF8.GetBytes(text);

    [Theory]
    [InlineData("v22.1.0/../../evil")]
    [InlineData("v22.1.0 x")]
    public async Task Node_s_version_is_checked_before_it_names_a_path(string version)
    {
        Add(NodeJs.Dist + "/index.json", $$"""[{"version":"{{version}}","files":["linux-arm64"]}]""");
        using AgentPackageCache cache = Cache();
        await Assert.ThrowsAsync<AgentInstallException>(() => new NodeJs().ResolveVersionAsync(Context(cache), default));
    }

    [Theory]
    [InlineData("1.0/../../evil")]
    [InlineData("..")]
    public async Task Copilot_s_version_is_checked_before_it_names_a_path(string version)
    {
        Add(Npm.Registry + "/@github/copilot/latest", $$$"""{"version":"{{{version}}}","dist":{"tarball":"https://registry.npmjs.org/x.tgz","integrity":"sha256-AAAA"}}""");
        using AgentPackageCache cache = Cache();
        await Assert.ThrowsAsync<AgentInstallException>(() => new Copilot().ResolveVersionAsync(Context(cache), default));
    }

    async Task<string> PiWrapperAsync(string bin)
    {
        var raw = new MemoryStream();
        using (var gz = new GZipStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new TarWriter(gz, TarEntryFormat.Pax))
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "package/package.json")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject { ["bin"] = new System.Text.Json.Nodes.JsonObject { ["pi"] = bin } }.ToJsonString())),
            });
        const string tarball = Npm.Registry + "/pi.tgz";
        _site[tarball] = raw.ToArray();
        string integrity = "sha512-" + Convert.ToBase64String(SHA512.HashData(raw.ToArray()));
        Add(Pi.Releases + "/1.0.0/package-lock.json", $$$$"""{"packages":{"node_modules/@earendil-works/pi-coding-agent":{"resolved":"{{{{tarball}}}}","integrity":"{{{{integrity}}}}"}}}""");
        Add(Pi.Releases + "/1.0.0", "{}");
        using AgentPackageCache cache = Cache();
        InMemoryFileSystem layer = PackageArchive.NewLayer();
        await new Pi().BuildLayerAsync(Context(cache), "1.0.0", layer, default);
        return Encoding.UTF8.GetString(await layer.ReadFileAsync("/usr/local/bin/pi"));
    }

    [Theory]
    [InlineData("dist/cli.js", "dist/cli.js")]
    [InlineData("./a b'c.js", "a b'\\''c.js")]
    public async Task Pi_s_program_is_one_quoted_word_of_its_wrapper(string bin, string quoted) =>
        Assert.Equal($"#!/bin/sh\nexec {NodeJs.Executable} '/opt/computerwelt/pi/1.0.0/node_modules/@earendil-works/pi-coding-agent/{quoted}' \"$@\"\n", await PiWrapperAsync(bin));

    [Theory]
    [InlineData("../../../../node/evil.js")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a\nb")]
    public async Task Pi_s_program_is_a_file_of_its_package(string bin) =>
        await Assert.ThrowsAsync<AgentInstallException>(() => PiWrapperAsync(bin));

    [Fact]
    public void Vibe_s_layer_is_keyed_by_the_whole_image_digest()
    {
        using AgentPackageCache cache = Cache();
        // Two images whose digests agree in what a short id shows.
        string a = "sha256:" + new string('a', 63) + "1", b = "sha256:" + new string('a', 63) + "2";
        Assert.NotEqual(new MistralVibe().LayerKey(Context(cache, a), "1.0"), new MistralVibe().LayerKey(Context(cache, b), "1.0"));
    }

    const string Wheel = "https://files.pythonhosted.org/packages/aa/bb/cc/Some.Pkg-1.0-py3-none-any.whl";
    const string PyPiJson = "https://pypi.org/pypi/some-pkg/1.0/json";
    static readonly string Good = new('1', 64), Bad = new('2', 64);

    static string Release(string file, string sha) => $$$"""{"urls":[{"filename":"{{{file}}}","url":"https://files.pythonhosted.org/packages/aa/bb/cc/{{{file}}}","digests":{"sha256":"{{{sha}}}"}}]}""";

    [Fact]
    public async Task A_wheel_s_hash_is_the_one_pypi_gives_the_host_not_the_container_s()
    {
        using AgentPackageCache cache = Cache();
        Add(PyPiJson, Release("Some.Pkg-1.0-py3-none-any.whl", Good));
        (string url, ExpectedHash hash) = await MistralVibe.PublishedWheelAsync(cache, Wheel, Good, default);
        Assert.Equal(Wheel, url);
        Assert.Equal(ExpectedHash.Sha256(Good).Value, hash.Value);
        await Assert.ThrowsAsync<AgentInstallException>(() => MistralVibe.PublishedWheelAsync(cache, Wheel, Bad, default));
    }

    [Fact]
    public async Task A_wheel_added_to_a_release_after_it_was_cached_is_found()
    {
        using AgentPackageCache cache = Cache();
        Add(PyPiJson, Release("Some.Pkg-1.0-cp313-cp313-any.whl", Bad));
        await Assert.ThrowsAsync<AgentInstallException>(() => MistralVibe.PublishedWheelAsync(cache, Wheel, Good, default));
        Add(PyPiJson, Release("Some.Pkg-1.0-py3-none-any.whl", Good));
        Assert.Equal(Wheel, (await MistralVibe.PublishedWheelAsync(cache, Wheel, Good, default)).Url);
    }

    [Theory]
    [InlineData("https://files.pythonhosted.org/packages/x/evil%2F..-1.0-py3-none-any.whl")]
    [InlineData("https://files.pythonhosted.org/packages/x/..-..-py3-none-any.whl")]
    [InlineData("https://files.pythonhosted.org/packages/x/nothing.whl")]
    public async Task A_wheel_s_file_name_is_checked_before_it_names_a_document(string url)
    {
        using AgentPackageCache cache = Cache();
        await Assert.ThrowsAsync<AgentInstallException>(() => MistralVibe.PublishedWheelAsync(cache, url, Good, default));
        Assert.Empty(_asked);
    }
}
