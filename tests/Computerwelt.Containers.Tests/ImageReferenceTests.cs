namespace Computerwelt.Containers.Tests;

public class ImageReferenceTests
{
    [Theory]
    [InlineData("alpine", "docker.io", "library/alpine", "latest", null)]
    [InlineData("alpine:3.22", "docker.io", "library/alpine", "3.22", null)]
    [InlineData("python:3.14-slim", "docker.io", "library/python", "3.14-slim", null)]
    [InlineData("user/app:v1", "docker.io", "user/app", "v1", null)]
    [InlineData("index.docker.io/library/debian", "docker.io", "library/debian", "latest", null)]
    [InlineData("ghcr.io/owner/repo/tool:1.2", "ghcr.io", "owner/repo/tool", "1.2", null)]
    [InlineData("localhost:5000/app", "localhost:5000", "app", "latest", null)]
    [InlineData("GHCR.io/owner/app:1", "ghcr.io", "owner/app", "1", null)] // a host has no case
    [InlineData("Index.Docker.IO/alpine", "docker.io", "library/alpine", "latest", null)]
    [InlineData("localhost/app:dev", "localhost", "app", "dev", null)]
    [InlineData("ghcr.io/a__b/c--d/e.f_g:1", "ghcr.io", "a__b/c--d/e.f_g", "1", null)]
    public void Parses_registry_repository_and_tag(string text, string registry, string repository, string? tag, string? digest)
    {
        ImageReference r = ImageReference.Parse(text);
        Assert.Equal(registry, r.Registry);
        Assert.Equal(repository, r.Repository);
        Assert.Equal(tag, r.Tag);
        Assert.Equal(digest, r.Digest);
    }

    [Fact]
    public void A_digest_pins_the_manifest()
    {
        string d = "sha256:" + new string('a', 64);
        ImageReference r = ImageReference.Parse($"alpine@{d}");
        Assert.Null(r.Tag);
        Assert.Equal(d, r.ManifestReference);
        Assert.Equal($"docker.io/library/alpine@{d}", r.ToString());
        Assert.Equal($"alpine@{d}", r.ToShortString());
    }

    [Fact]
    public void Docker_hub_is_reached_on_its_api_host() =>
        Assert.Equal("registry-1.docker.io", ImageReference.Parse("alpine").ApiHost);

    [Theory]
    [InlineData("Alpine")]
    [InlineData("alpine:")]
    [InlineData("alpine:-x")]
    [InlineData("alpine@sha256:abc")]
    [InlineData("a//b")]
    [InlineData("ghcr.io/")]
    // "." and ".." would name another repository once the path is joined (a cache path, a URL,
    // an allowlist pattern), so the distribution grammar's separators come only between letters and digits.
    [InlineData("localhost:5000/a/../../tmp/x:evil")]
    [InlineData("localhost:5000/../docker.io/library/alpine")]
    [InlineData("localhost:5000/allowed/../evil/img")]
    [InlineData("ghcr.io/./x")]
    [InlineData("ghcr.io/.x")]
    [InlineData("ghcr.io/x.")]
    [InlineData("ghcr.io/a___b")]
    [InlineData("ghcr.io/a-")]
    [InlineData("bad_host.io/x")]
    [InlineData("-bad.io/x")]
    [InlineData("host.io:99999/x")]
    public void Refuses_a_malformed_reference(string text) =>
        Assert.Throws<FormatException>(() => ImageReference.Parse(text));

    [Fact]
    public void Parses_a_bearer_challenge()
    {
        Dictionary<string, string> p = RegistryClient.ParseChallenge(
            "realm=\"https://auth.docker.io/token\",service=\"registry.docker.io\",scope=\"repository:library/alpine:pull\"");
        Assert.Equal("https://auth.docker.io/token", p["realm"]);
        Assert.Equal("registry.docker.io", p["service"]);
        Assert.Equal("repository:library/alpine:pull", p["scope"]);
    }
}
