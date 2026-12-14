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
using System.Runtime.InteropServices;
using System.Threading;

namespace Wacs.Core.Runtime.Types
{
    /// <summary>A memory-mapped region that backs a linear memory (<see cref="MemoryInstance"/>).</summary>
    public sealed partial class MappedMemory : IDisposable
    {
        readonly MemoryMappedFile? _file;
        readonly bool _ownsFile;
        readonly MemoryMappedViewAccessor? _view;
        // What keeps the region mapped: the view's handle, or a private anonymous mapping's.
        readonly SafeHandle _handle;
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
            _handle = _view.SafeMemoryMappedViewHandle;
            Capacity = capacity;
        }

        MappedMemory(AnonymousMapping mapping, long capacity)
        {
            _handle = mapping;
            _address = mapping.DangerousGetHandle();
            Capacity = capacity;
        }

        /// <summary>
        /// A new zeroed region of <paramref name="capacity"/> bytes in private anonymous memory (Linux;
        /// elsewhere what <see cref="Create"/> makes without a backing file), with transparent huge pages
        /// asked for when <paramref name="hugePages"/>: 2 MiB pages where the host allows them
        /// (<c>/sys/kernel/mm/transparent_hugepage/enabled</c> at <c>madvise</c> or <c>always</c>), which a
        /// guest's spread of memory accesses misses the host's TLB in far less often than 4 KiB pages.
        /// Such memory is not backed by a file, so the OS pages it out only to swap, and it has no
        /// copy-on-write views (<see cref="CopyOnWrite"/>).
        /// </summary>
        public static MappedMemory CreateAnonymous(long capacity, bool hugePages)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (!OperatingSystem.IsLinux())
            {
                MemoryMappedFile file = MemoryMappedFile.CreateNew(null, capacity, MemoryMappedFileAccess.ReadWrite,
                    MemoryMappedFileOptions.DelayAllocatePages, HandleInheritability.None);
                return new MappedMemory(file, true, capacity, MemoryMappedFileAccess.ReadWrite);
            }
            return new MappedMemory(AnonymousMapping.Map(capacity, hugePages), capacity);
        }

        /// <summary>Whether the region is private anonymous memory (<see cref="CreateAnonymous"/>).</summary>
        public bool IsAnonymous => _file is null;

        /// <summary>A private anonymous mapping (Linux), unmapped when its last user is gone.</summary>
        sealed partial class AnonymousMapping : SafeHandle
        {
            readonly nuint _length;

            AnonymousMapping(nint address, nuint length) : base(0, ownsHandle: true)
            {
                SetHandle(address);
                _length = length;
            }

            public override bool IsInvalid => handle == 0;

            public static AnonymousMapping Map(long capacity, bool hugePages)
            {
                const int PROT_READ = 1, PROT_WRITE = 2, MAP_PRIVATE = 0x02, MAP_ANONYMOUS = 0x20, MAP_NORESERVE = 0x4000;
                const int MADV_HUGEPAGE = 14;
                nint address = mmap(0, (nuint)capacity, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
                if (address == -1) throw new OutOfMemoryException($"could not map {capacity} bytes (errno {Marshal.GetLastPInvokeError()})");
                // Advice only: a host without transparent huge pages keeps 4 KiB pages.
                if (hugePages) _ = madvise(address, (nuint)capacity, MADV_HUGEPAGE);
                return new AnonymousMapping(address, (nuint)capacity);
            }

            protected override bool ReleaseHandle() => munmap(handle, _length) == 0;

            [LibraryImport("libc", SetLastError = true)]
            private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

            [LibraryImport("libc", SetLastError = true)]
            private static partial int madvise(nint addr, nuint length, int advice);

            [LibraryImport("libc", SetLastError = true)]
            private static partial int munmap(nint addr, nuint length);
        }

        // Declared before BackingDirectory: static initialisers run in order, and its default reads this.
        /// <summary>
        /// This process's own folder under the temporary folder, made on first use with mode 0700 and a
        /// name nobody can guess or make first. A guest's memory and its snapshots go there: a shared,
        /// predictable folder would let another local user open a file in the moment before it is
        /// unlinked, and read that guest's memory through it from then on.
        /// </summary>
        static readonly Lazy<string> PrivateDirectory = new(() =>
        {
            string path = Directory.CreateTempSubdirectory("computerwelt-memory-").FullName;
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { Directory.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            };
            return path;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// Where regions are backed by a file (Linux only; null: anonymous shared memory everywhere).
        /// <c>$COMPUTERWELT_MEMORY_DIR</c> when set (<c>none</c> for null), else a folder in the
        /// temporary folder. A region's file has no name once open and takes its capacity on disk
        /// while the region lives.
        /// </summary>
        public static string? BackingDirectory { get; set; } = DefaultBackingDirectory();

        /// <summary>The folder files of memory go in when <see cref="BackingDirectory"/> is null: snapshots still go to disk.</summary>
        public static string ScratchDirectory => BackingDirectory ?? PrivateDirectory.Value;

        static string? DefaultBackingDirectory()
        {
            string? env = Environment.GetEnvironmentVariable("COMPUTERWELT_MEMORY_DIR");
            if (string.Equals(env, "none", StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return OperatingSystem.IsLinux() ? PrivateDirectory.Value : null;
        }


        /// <summary>Owner read and write only: what a file of guest memory is created with.</summary>
        public const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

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
                var create = new FileStreamOptions
                {
                    Mode              = FileMode.CreateNew,
                    Access            = FileAccess.ReadWrite,
                    Share             = FileShare.None,
                    PreallocationSize = capacity,
                    BufferSize        = 0,
                };
                if (!OperatingSystem.IsWindows()) create.UnixCreateMode = PrivateFileMode;
                var stream = new FileStream(path, create);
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
        public MappedMemory CopyOnWrite() => _file is { } file
            ? new(file, false, Capacity, MemoryMappedFileAccess.CopyOnWrite)
            : throw new InvalidOperationException("anonymous memory has no copy-on-write views");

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
            try { _handle.DangerousAddRef(ref added); }
            catch (ObjectDisposedException) { return false; }
            return added;
        }

        /// <summary>Ends a use <see cref="AddUser"/> began.</summary>
        public void RemoveUser() => _handle.DangerousRelease();

        /// <summary>
        /// Unmaps the region once the last user is gone (at once without any).
        /// The address stays valid for those users until then.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_view is null)
            {
                _handle.Dispose();
                return;
            }
            _view.Dispose();
            if (_ownsFile) _file!.Dispose();
        }
    }
}
