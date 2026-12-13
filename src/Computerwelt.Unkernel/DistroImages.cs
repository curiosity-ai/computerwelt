// Port of js/node/distro-fetch.ts (fetchDistro): a named distro image as a
// local file that LinuxSandboxBuilder.WithDistro takes, downloaded once from
// the unkernel release the bundled kernel goes with and kept in a cache
// directory. Upstream reads the release's distros.json for the sizes and
// SHA-256s; here they are pinned in code (DistroImages.Known), so what is
// downloaded is checked against a hash this package carries rather than one
// the same server serves. Files are written under a unique name and renamed
// into place once checked, so callers fetching at the same time never see a
// partial file; a cached image is hashed once, and a sidecar
// (<image>.verified: size, mtime, SHA-256) trusts it while its size and mtime
// still match.
//
// Nothing here runs unless called: building a sandbox never goes to the
// network for a distro.
using System.Globalization;
using System.Security.Cryptography;

namespace Computerwelt.Unkernel;

/// <summary>A distro image of the release (distros.json, one entry).</summary>
/// <param name="Name">The distro's name (<c>[a-z0-9]+</c>), what <c>/usr/lib/kw-distro</c> says.</param>
/// <param name="File">The image's file name in the release.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Sha256">Its SHA-256, lowercase hex.</param>
/// <param name="Image">The image id, <c>/usr/lib/kw-image</c>.</param>
/// <param name="Title">How to name it to a person.</param>
public sealed record DistroImage(string Name, string File, long Size, string Sha256, string Image, string Title);

/// <summary>What <see cref="DistroImages.FetchAsync"/> is doing, for a progress display.</summary>
/// <param name="Image">The image.</param>
/// <param name="Stage"><c>cached</c>, <c>verify</c>, <c>download</c> or <c>done</c>.</param>
/// <param name="Bytes">Bytes downloaded or hashed so far.</param>
public readonly record struct DistroFetchProgress(DistroImage Image, string Stage, long Bytes);

/// <summary>
/// The distro images that go with the bundled kernel (js/node/distro-fetch.ts), and their download.
/// </summary>
public static class DistroImages
{
    /// <summary>The GitHub repository whose releases carry the images.</summary>
    public const string ReleaseRepository = "pithings/unkernel";

    /// <summary>The release the bundled kernel goes with (kernel/README.md), whose images these are.</summary>
    public const string Release = "v0.3.0-261208-e33fa0c";

    /// <summary>Where the release's files are.</summary>
    public static Uri ReleaseUrl { get; } = new($"https://github.com/{ReleaseRepository}/releases/download/{Release}/");

    /// <summary>Debian 13 (trixie), with apt.</summary>
    public static DistroImage Debian { get; } = new("debian", "debian.erofs", 77_791_232, "15c80aff5089bf6cbcd82964bcecafa1bea5086aa526170bcbd4974b947cdf78", "debian-13.7-f690ed220a14dcec", "Debian 13 (trixie)");

    /// <summary>Alpine 3.24, with apk.</summary>
    public static DistroImage Alpine { get; } = new("alpine", "alpine.erofs", 4_046_848, "dc82c43f120ba8e0ff9444dc80da489519c8e97fcd9c979b99630e12f297046a", "alpine-3.24.4-aec4c39d8fbadfdc", "Alpine 3.24");

    /// <summary>The release's images, Alpine first, then by name (distros.json's order).</summary>
    public static IReadOnlyList<DistroImage> Known { get; } = [Alpine, Debian];

    /// <summary>The image named <paramref name="name"/>, or null.</summary>
    public static DistroImage? Find(string name) => Known.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    /// <summary>
    /// The path of <paramref name="image"/> in <paramref name="cacheDirectory"/>, downloaded (and checked
    /// against its size and SHA-256) when it is not there or does not match. <paramref name="baseUrl"/>
    /// replaces the release's (a mirror); the bytes are checked the same.
    /// </summary>
    /// <exception cref="InvalidDataException">What was downloaded is not the image (size or SHA-256).</exception>
    public static async Task<string> FetchAsync(
        DistroImage                    image,
        string                         cacheDirectory,
        HttpClient?                    client            = null,
        Uri?                           baseUrl           = null,
        IProgress<DistroFetchProgress>? progress         = null,
        CancellationToken              cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentException.ThrowIfNullOrEmpty(cacheDirectory);

        Directory.CreateDirectory(cacheDirectory);
        string path = Path.Combine(cacheDirectory, image.Sha256[..16] + "-" + image.File);

        if (File.Exists(path))
        {
            if (Verified(path, image))
            {
                progress?.Report(new(image, "cached", image.Size));
                return path;
            }

            progress?.Report(new(image, "verify", 0));
            if (await HashAsync(path, cancellationToken).ConfigureAwait(false) == image.Sha256 && new FileInfo(path).Length == image.Size)
            {
                MarkVerified(path, image);
                return path;
            }

            File.Delete(path);
        }

        bool own = client is null;
        client ??= new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        string temp = path + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)) + ".part";

        try
        {
            var url = new Uri(baseUrl ?? ReleaseUrl, image.File);
            using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long got = 0;

            await using (Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                byte[] buffer = new byte[1 << 16];
                int n;

                while ((n = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    got += n;
                    if (got > image.Size) throw new InvalidDataException($"{url}: more than the {image.Size} bytes of {image.File}");

                    sha.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    progress?.Report(new(image, "download", got));
                }
            }

            if (got != image.Size) throw new InvalidDataException($"{url}: {got} bytes, {image.File} has {image.Size}");

            string hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (hash != image.Sha256) throw new InvalidDataException($"{url}: SHA-256 {hash}, {image.File} has {image.Sha256}");

            File.Move(temp, path, overwrite: true);
            MarkVerified(path, image);
            progress?.Report(new(image, "done", got));
            return path;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (own) client.Dispose();
        }
    }

    /// <summary>Whether the sidecar says this file, at its size and mtime, was checked against the image's SHA-256.</summary>
    static bool Verified(string path, DistroImage image)
    {
        string sidecar = path + ".verified";
        if (!File.Exists(sidecar)) return false;

        var info = new FileInfo(path);
        return File.ReadAllText(sidecar) == Seal(info, image);
    }

    static void MarkVerified(string path, DistroImage image) => File.WriteAllText(path + ".verified", Seal(new FileInfo(path), image));

    static string Seal(FileInfo info, DistroImage image) =>
        string.Create(CultureInfo.InvariantCulture, $"size={info.Length} mtime={info.LastWriteTimeUtc.Ticks} sha256={image.Sha256}");

    static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
    }
}
