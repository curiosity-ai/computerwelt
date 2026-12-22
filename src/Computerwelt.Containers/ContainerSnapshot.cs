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
/// <remarks>
/// A snapshot, encoded or not, is a secret: keep it as you would the keys the container was given.
/// It holds the machine's whole memory, with whatever its programs had in theirs (their environment
/// included), and in its header, readable, the container's environment variables. Those given with
/// <see cref="ContainerBuilder.WithSecretEnvironmentVariable"/> are named there without their values,
/// but a program that was running with one still has it in memory. A key the network adds to requests
/// (<see cref="Computerwelt.Unkernel.Network.HttpInterceptionOptions"/>) never enters the machine, nor a snapshot.
/// </remarks>
public sealed class ContainerSnapshot
{
    const string Magic = "CWCSNAP1";

    internal ContainerSnapshot(KernelSnapshot kernel, string imageConfigDigest, int lowers, IReadOnlyList<string> volumePaths, string holder, string id,
        string hostname, string workingDirectory, string? user, IReadOnlyDictionary<string, string> environment, IReadOnlyList<string> secrets)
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
        SecretVariables = secrets;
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

    /// <summary>The secret variables the container had (<see cref="ContainerBuilder.WithSecretEnvironmentVariable"/>), whose values are not here.</summary>
    public IReadOnlyList<string> SecretVariables { get; }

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
            ["secrets"] = new JsonArray([.. SecretVariables.Select(n => (JsonNode)n)]),
        };
        byte[] header = Encoding.UTF8.GetBytes(h.ToJsonString());
        Span<byte> u32 = stackalloc byte[4];
        destination.Write(Encoding.ASCII.GetBytes(Magic));
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)header.Length);
        destination.Write(u32);
        destination.Write(header);
        Kernel.Encode(destination);
    }

    /// <summary>The largest header a snapshot may have: a container's state is a few KiB.</summary>
    internal const int MaxHeaderBytes = 1 << 20;

    /// <summary>Reads a snapshot <see cref="Encode"/> wrote.</summary>
    public static ContainerSnapshot Decode(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Span<byte> head = stackalloc byte[Magic.Length + 4];
        source.ReadExactly(head);
        if (!head[..Magic.Length].SequenceEqual(Encoding.ASCII.GetBytes(Magic))) throw new SnapshotException("not a container snapshot");
        // A snapshot is input, possibly not one this host wrote: the header's length is bounded
        // before anything is allocated for it, and every field is checked before it is used.
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(head[Magic.Length..]);
        if (length > MaxHeaderBytes) throw new SnapshotException($"container snapshot: a header of {length} bytes (at most {MaxHeaderBytes})");
        byte[] hb = new byte[length];
        try
        {
            source.ReadExactly(hb);
        }
        catch (EndOfStreamException e)
        {
            throw new SnapshotException("container snapshot: the header is cut short", e);
        }
        JsonObject h;
        try
        {
            h = JsonNode.Parse(hb)?.AsObject() ?? throw new SnapshotException("container snapshot: no header");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new SnapshotException("container snapshot: a malformed header", e);
        }
        KernelSnapshot kernel = KernelSnapshot.Decode(source);
        try
        {
            string holder = (string)h["holder"]!;
            if (holder.Length is 0 or > 10 || !holder.All(char.IsAsciiDigit) || !int.TryParse(holder, System.Globalization.CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                throw new FormatException("the namespace holder is not a pid");
            int lowers = (int)h["lowers"]!;
            if (lowers is < 1 or > 128) throw new FormatException("a layer count out of range");
            string hostname = (string)h["hostname"]!;
            if (hostname.Length is 0 or > 64 || hostname[0] == '-' || !hostname.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
                throw new FormatException("a hostname a container cannot have");
            string id = (string)h["id"]!;
            if (id.Length is 0 or > 128 || !id.All(char.IsAsciiLetterOrDigit)) throw new FormatException("an id a container cannot have");
            string? user = (string?)h["user"];
            if (user is not null && (user.Length > 256 || user.Any(c => c < ' ' || c is '\'' or '"' or '`' or '$' or '\\')))
                throw new FormatException("a user a container cannot have");
            var env = h["env"]!.AsObject().ToDictionary(kv => kv.Key, kv => (string)kv.Value!, StringComparer.Ordinal);
            if (env.Any(kv => kv.Key.Length == 0 || kv.Key[0] == '-' || kv.Key.Contains('=') || kv.Key.Contains('\0') || kv.Value.Contains('\0')))
                throw new FormatException("an environment variable a container cannot have");
            // Absent from a snapshot written before variables could be marked: every value is in "env".
            List<string> secrets = [.. (h["secrets"]?.AsArray() ?? []).Select(n => (string)n!)];
            if (secrets.Any(n => n.Length == 0 || n[0] == '-' || n.Contains('=') || n.Contains('\0')))
                throw new FormatException("an environment variable a container cannot have");
            return new ContainerSnapshot(kernel, (string)h["image"]!, lowers,
                [.. h["volumes"]!.AsArray().Select(n => Container.CheckPath((string)n!, "volume"))], holder, id, hostname,
                Container.CheckPath((string)h["workdir"]!, "workdir"), user, env, secrets);
        }
        catch (Exception e) when (e is InvalidOperationException or NullReferenceException or FormatException or JsonException or ArgumentException or InvalidCastException)
        {
            throw new SnapshotException("container snapshot: a malformed header", e);
        }
    }
}
