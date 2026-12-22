using Computerwelt.Unkernel.Network;

namespace Computerwelt.Containers.Docker;

/// <summary>
/// What the host allows a shell's <c>docker</c> command: which images, which network, how many
/// containers and how large. A script can narrow any of it (<c>--network none</c>, <c>-m</c>) and
/// widen none of it.
/// </summary>
public sealed record DockerOptions
{
    /// <summary>Where images are pulled to and run from; default the shared cache (<see cref="ImageStore.DefaultDirectory"/>).</summary>
    public ImageStore? ImageStore { get; init; }

    /// <summary>
    /// The images a script may run or pull, as patterns read the way a reference is
    /// (<c>[registry/]repository[:tag][@digest]</c>), with <c>*</c> for any run of characters within
    /// one of those parts. A pattern without a registry names Docker Hub's images
    /// (<c>python:3.*</c>, <c>acme/*</c>); another registry's need its host in the pattern
    /// (<c>ghcr.io/acme/*</c>, <c>*.example.com/app:*</c>). Without a tag it is <c>latest</c>, or any
    /// tag when the name ends in <c>*</c>. A reference by digest takes a pattern that names the
    /// digest or allows every tag. <c>*</c> alone allows any image of any registry. Empty by
    /// default: no image at all, until the host names some.
    /// </summary>
    public IReadOnlyList<string> AllowedImages { get; init; } = [];

    /// <summary>
    /// The most the host lets an image be pulled: <see cref="PullPolicy.IfNotPresent"/> (default; and
    /// <c>--pull always</c> is honoured), or <see cref="PullPolicy.Never"/>: only images already in the store.
    /// </summary>
    public PullPolicy PullPolicy { get; init; } = PullPolicy.IfNotPresent;

    /// <summary>The network a container gets (only the hosts it allows); null, the default: none.</summary>
    public NetworkOptions? Network { get; init; }

    /// <summary>A PEM bundle the containers trust as well (an intercepting proxy's CA).</summary>
    public string? TrustedCertificates { get; init; }

    /// <summary>The most containers with a machine at once (running, or starting). Default 2.</summary>
    public int MaxContainers { get; init; } = 2;

    /// <summary>Guest memory of a container in MiB, and the most <c>-m</c> may ask for. Default 1024.</summary>
    public int MemoryMiB { get; init; } = 1024;

    /// <summary>
    /// The longest a detached container (<c>docker run -d</c>) runs before it is stopped; a container
    /// run in the foreground is bound by the shell's own timeout. Default 30 minutes.
    /// </summary>
    public TimeSpan MaxLifetime { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>The most output kept for <c>docker logs</c>, per stream and container. Default 1 MiB.</summary>
    public int MaxLogBytes { get; init; } = 1 << 20;

    /// <summary>
    /// The most exited containers whose record and output are kept, for <c>docker ps -a</c> and
    /// <c>docker logs</c>; the oldest go first. Default 64.
    /// </summary>
    public int MaxExitedContainers { get; init; } = 64;

    /// <summary>Where the sandbox's host diagnostics go; default nowhere.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// Anything else for each container, applied after what the command sets, so that it wins over
    /// the script's options (<c>-e</c>, <c>-u</c>, <c>-w</c>). A network it gives is not given to a
    /// container run with <c>--network none</c>.
    /// </summary>
    public Action<ContainerBuilder>? ConfigureContainer { get; init; }
}
