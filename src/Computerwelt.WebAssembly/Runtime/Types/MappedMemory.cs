// Computerwelt: linear memory in a memory-mapped region instead of a managed
// byte[] (MemoryInstance's second backing). On Linux the region is a file
// in BackingDirectory (the temporary folder by default) that has no name
// once open, preallocated to its capacity: the kernel can write pages the
// guest is not using back to it and drop them, as it does any file's pages,
// where anonymous memory could only go to swap, which a server or a
// container often has none of. Preallocating is what keeps a full disk from
// failing a page fault (SIGBUS) instead of the allocation: a region that
// cannot have its space is anonymous shared memory instead, as it is on
// Windows and macOS (a section the paging file backs, an unlinked shm
// object) and with BackingDirectory null. It is mapped once at its
// capacity, the most the memory can grow to: growth never copies and the
// base never moves, which is what lets several threads (an SMP kernel's
// CPUs) run on one memory, and lets a memory be larger than a byte[]
// (Array.MaxLength, 2047 MiB). Pages are committed on first touch
// (DelayAllocatePages on Windows; sparse on Unix), so a reservation costs
// address space, not memory.
//
// A copy-on-write view of another mapping (CopyOnWrite) starts with that
// mapping's bytes and copies a page only when it is written: a snapshot
// kept as a mapping forks without copying memory.

using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Wacs.Core.Runtime.Types
{
    /// <summary>A memory-mapped region that backs a linear memory (<see cref="MemoryInstance"/>).</summary>
    public sealed class MappedMemory : IDisposable
    {
        readonly MemoryMappedFile _file;
        readonly bool _ownsFile;
        readonly MemoryMappedViewAccessor _view;
        nint _address;
        int _disposed;

        MappedMemory(MemoryMappedFile file, bool ownsFile, long capacity, MemoryMappedFileAccess access)
        {
            _file = file;
            _ownsFile = ownsFile;
            _view = file.CreateViewAccessor(0, capacity, access);
            // The view's base: DangerousGetHandle is the mapping's address (a
            // view at offset 0 has no PointerOffset). The view's handle counts
            // its users (AddUser): it unmaps when the last one is gone, after
            // Dispose, or when the GC finalizes an abandoned region.
            _address = _view.SafeMemoryMappedViewHandle.DangerousGetHandle() + (nint)_view.PointerOffset;
            Capacity = capacity;
        }

        /// <summary>
        /// Where regions are backed by a file (Linux only; null: anonymous shared memory everywhere).
        /// <c>$COMPUTERWELT_MEMORY_DIR</c> when set (<c>none</c> for null), else a folder in the
        /// temporary folder. A region's file has no name once open and takes its capacity on disk
        /// while the region lives.
        /// </summary>
        public static string? BackingDirectory { get; set; } = DefaultBackingDirectory();

        /// <summary>The folder files of memory go in when <see cref="BackingDirectory"/> is null: snapshots still go to disk.</summary>
        public static string ScratchDirectory => BackingDirectory ?? Path.Combine(Path.GetTempPath(), "computerwelt-memory");

        static string? DefaultBackingDirectory()
        {
            string? env = Environment.GetEnvironmentVariable("COMPUTERWELT_MEMORY_DIR");
            if (string.Equals(env, "none", StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return OperatingSystem.IsLinux() ? Path.Combine(Path.GetTempPath(), "computerwelt-memory") : null;
        }

        /// <summary>A new zeroed region of <paramref name="capacity"/> bytes (a multiple of the page size).</summary>
        public static MappedMemory Create(long capacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (OperatingSystem.IsLinux() && BackingDirectory is { } directory && TryCreateFile(directory, capacity) is { } stream)
            {
                MemoryMappedFile mapped = MemoryMappedFile.CreateFromFile(stream, null, capacity, MemoryMappedFileAccess.ReadWrite,
                    HandleInheritability.None, leaveOpen: false);
                return new MappedMemory(mapped, true, capacity, MemoryMappedFileAccess.ReadWrite);
            }

            MemoryMappedFile file = MemoryMappedFile.CreateNew(null, capacity, MemoryMappedFileAccess.ReadWrite,
                MemoryMappedFileOptions.DelayAllocatePages, HandleInheritability.None);
            return new MappedMemory(file, true, capacity, MemoryMappedFileAccess.ReadWrite);
        }

        /// <summary>
        /// A file of <paramref name="capacity"/> bytes with its space allocated, unlinked; null when the
        /// folder cannot have it (no space, no permission): the region is anonymous memory then.
        /// </summary>
        static FileStream? TryCreateFile(string directory, long capacity)
        {
            string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mem");
            try
            {
                Directory.CreateDirectory(directory);
                var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode              = FileMode.CreateNew,
                    Access            = FileAccess.ReadWrite,
                    Share             = FileShare.None,
                    PreallocationSize = capacity,
                    BufferSize        = 0,
                });
                File.Delete(path);
                stream.SetLength(capacity);
                return stream;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return null;
            }
        }

        /// <summary>
        /// The first <paramref name="capacity"/> bytes of <paramref name="file"/>, which is never
        /// written again, as a region that is only read and given copy-on-write views (a snapshot's
        /// memory, written out). The region owns the file from here on.
        /// </summary>
        public static MappedMemory OpenFrozen(FileStream file, long capacity)
        {
            MemoryMappedFile mapped = MemoryMappedFile.CreateFromFile(file, null, capacity, MemoryMappedFileAccess.CopyOnWrite,
                HandleInheritability.None, leaveOpen: false);
            return new MappedMemory(mapped, true, capacity, MemoryMappedFileAccess.Read);
        }

        /// <summary>
        /// A private copy-on-write view of this region: it reads what this one holds
        /// and copies a page on its first write; writes to it are never seen here.
        /// This region must not be written while views of it are in use (a frozen
        /// snapshot): a page not yet copied would show the write.
        /// </summary>
        public MappedMemory CopyOnWrite() => new(_file, false, Capacity, MemoryMappedFileAccess.CopyOnWrite);

        /// <summary>The bytes mapped: the most the memory can hold.</summary>
        public long Capacity { get; }

        /// <summary>The region's address in this process (0 once disposed).</summary>
        public nint Address => _address;

        /// <summary>The first byte of the region.</summary>
        public ref byte Base
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                // unsafe: a mapped region is not a managed object, so the only route
                // from its address to a ref (or a Span, MemoryMarshal.CreateSpan over
                // this ref) is a pointer. Callers stay within Capacity (MemoryInstance
                // bounds-checks every wasm access against the memory's length).
                unsafe { return ref *(byte*)_address; }
            }
        }

        /// <summary>
        /// Keeps the region mapped until <see cref="RemoveUser"/>, whatever
        /// <see cref="Dispose"/> does meanwhile: a thread that may still run code
        /// on the memory holds a use. False once the region is gone.
        /// </summary>
        public bool AddUser()
        {
            bool added = false;
            try { _view.SafeMemoryMappedViewHandle.DangerousAddRef(ref added); }
            catch (ObjectDisposedException) { return false; }
            return added;
        }

        /// <summary>Ends a use <see cref="AddUser"/> began.</summary>
        public void RemoveUser() => _view.SafeMemoryMappedViewHandle.DangerousRelease();

        /// <summary>
        /// Unmaps the region once the last user is gone (at once without any).
        /// The address stays valid for those users until then.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _view.Dispose();
            if (_ownsFile) _file.Dispose();
        }
    }
}
