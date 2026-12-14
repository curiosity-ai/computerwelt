namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// The program's filesystem, refusing a path with a NUL in it as CPython does: a
/// <c>ValueError: embedded null byte</c> before storage is asked anything.
/// </summary>
/// <remarks>
/// A C path ends at its first NUL, so CPython refuses such a path outright rather than act
/// on a different file from the one named; a virtual filesystem would otherwise create a
/// name no real one can hold. The existence tests answer false instead, as
/// <c>os.path.exists</c> does.
/// </remarks>
internal sealed class NullCheckedFileSystem(IPyFileSystem inner) : IPyFileSystem
{
    /// <summary>Wraps <paramref name="fileSystem"/>, once.</summary>
    public static IPyFileSystem Wrap(IPyFileSystem fileSystem) =>
        fileSystem as NullCheckedFileSystem ?? new NullCheckedFileSystem(fileSystem);

    /// <inheritdoc />
    public string WorkingDirectory => inner.WorkingDirectory;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> Environment => inner.Environment;

    /// <inheritdoc />
    public bool Exists(string path) => !HasNull(path) && inner.Exists(path);

    /// <inheritdoc />
    public bool IsFile(string path) => !HasNull(path) && inner.IsFile(path);

    /// <inheritdoc />
    public bool IsDirectory(string path) => !HasNull(path) && inner.IsDirectory(path);

    /// <inheritdoc />
    public byte[] Read(string path) => inner.Read(Checked(path));

    /// <inheritdoc />
    public void Write(string path, byte[] content) => inner.Write(Checked(path), content);

    /// <inheritdoc />
    public void Append(string path, byte[] content) => inner.Append(Checked(path), content);

    /// <inheritdoc />
    public void Remove(string path) => inner.Remove(Checked(path));

    /// <inheritdoc />
    public void CreateDirectory(string path, bool parents, bool existsOk) =>
        inner.CreateDirectory(Checked(path), parents, existsOk);

    /// <inheritdoc />
    public void RemoveDirectory(string path) => inner.RemoveDirectory(Checked(path));

    /// <inheritdoc />
    public IReadOnlyList<string> List(string path) => inner.List(Checked(path));

    /// <inheritdoc />
    public long Size(string path) => inner.Size(Checked(path));

    /// <inheritdoc />
    public void Rename(string from, string to) => inner.Rename(Checked(from), Checked(to));

    /// <inheritdoc />
    public int Mode(string path) => inner.Mode(Checked(path));

    /// <inheritdoc />
    public double ModifiedAt(string path) => inner.ModifiedAt(Checked(path));

    private static bool HasNull(string path) => path.Contains('\0', StringComparison.Ordinal);

    private static string Checked(string path) =>
        HasNull(path) ? throw new PyRaise(PyErrors.ValueError("embedded null byte")) : path;
}
