using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Computerwelt.Unkernel;

namespace Computerwelt.Containers;

/// <summary>
/// A saved container (<see cref="Container.SnapshotAsync"/>): its machine, and what the host
/// needs to keep running processes in it. Resume it with
/// <see cref="ContainerBuilder.FromSnapshot"/> on a builder for the same image, layers and
/// volume paths: the files of the image, the layers and the volumes are the host's, served
/// again by the restored machine, and are not in the snapshot. What the container wrote over
/// the image (its writable layer, in guest memory) is.
/// </summary>
public sealed class ContainerSnapshot
{
    const string Magic = "CWCSNAP1";

    internal ContainerSnapshot(KernelSnapshot kernel, string imageConfigDigest, int lowers, IReadOnlyList<string> volumePaths, string holder, string id,
        string hostname, string workingDirectory, string? user, IReadOnlyDictionary<string, string> environment)
    {
        Kernel = kernel;
        ImageConfigDigest = imageConfigDigest;
        Lowers = lowers;
        VolumePaths = volumePaths;
        Holder = holder;
        Id = id;
        Hostname = hostname;
        WorkingDirectory = workingDirectory;
        User = user;
        Environment = environment;
    }

    /// <summary>The machine.</summary>
    public KernelSnapshot Kernel { get; }

    /// <summary>The image's config digest; a restore must be given the same image.</summary>
    public string ImageConfigDigest { get; }

    /// <summary>The read-only layers mounted (the image, then each extra layer).</summary>
    public int Lowers { get; }

    /// <summary>The volumes' container paths, in order.</summary>
    public IReadOnlyList<string> VolumePaths { get; }

    /// <summary>The container's id.</summary>
    public string Id { get; }

    internal string Holder { get; }
    internal string Hostname { get; }
    internal string WorkingDirectory { get; }
    internal string? User { get; }
    internal IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>Writes the snapshot: a header of the container's state, then the machine (<see cref="KernelSnapshot.Encode(Stream)"/>).</summary>
    public void Encode(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var h = new JsonObject
        {
            ["image"] = ImageConfigDigest,
            ["lowers"] = Lowers,
            ["volumes"] = new JsonArray([.. VolumePaths.Select(p => (JsonNode)p)]),
            ["holder"] = Holder,
            ["id"] = Id,
            ["hostname"] = Hostname,
            ["workdir"] = WorkingDirectory,
            ["user"] = User,
            ["env"] = new JsonObject([.. Environment.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
        };
        byte[] header = Encoding.UTF8.GetBytes(h.ToJsonString());
        Span<byte> u32 = stackalloc byte[4];
        destination.Write(Encoding.ASCII.GetBytes(Magic));
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)header.Length);
        destination.Write(u32);
        destination.Write(header);
        Kernel.Encode(destination);
    }

    /// <summary>Reads a snapshot <see cref="Encode"/> wrote.</summary>
    public static ContainerSnapshot Decode(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Span<byte> head = stackalloc byte[Magic.Length + 4];
        source.ReadExactly(head);
        if (!head[..Magic.Length].SequenceEqual(Encoding.ASCII.GetBytes(Magic))) throw new SnapshotException("not a container snapshot");
        byte[] hb = new byte[BinaryPrimitives.ReadUInt32LittleEndian(head[Magic.Length..])];
        source.ReadExactly(hb);
        JsonObject h = JsonNode.Parse(hb)?.AsObject() ?? throw new SnapshotException("container snapshot: no header");
        KernelSnapshot kernel = KernelSnapshot.Decode(source);
        try
        {
            return new ContainerSnapshot(kernel, (string)h["image"]!, (int)h["lowers"]!,
                [.. h["volumes"]!.AsArray().Select(n => (string)n!)], (string)h["holder"]!, (string)h["id"]!, (string)h["hostname"]!,
                (string)h["workdir"]!, (string?)h["user"],
                h["env"]!.AsObject().ToDictionary(kv => kv.Key, kv => (string)kv.Value!, StringComparer.Ordinal));
        }
        catch (Exception e) when (e is InvalidOperationException or NullReferenceException or FormatException or JsonException)
        {
            throw new SnapshotException("container snapshot: a malformed header", e);
        }
    }
}
