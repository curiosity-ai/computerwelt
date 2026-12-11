// Computerwelt: linear memory in a memory-mapped region instead of a managed
// byte[] (MemoryInstance's second backing). The region is anonymous shared
// memory (MemoryMappedFile.CreateNew with no name: on Linux and macOS an
// unlinked shm object or memfd, on Windows a section backed by the paging
// file), so no file on disk holds guest memory. It is mapped once at its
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

        /// <summary>A new zeroed region of <paramref name="capacity"/> bytes (a multiple of the page size).</summary>
        public static MappedMemory Create(long capacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            MemoryMappedFile file = MemoryMappedFile.CreateNew(null, capacity, MemoryMappedFileAccess.ReadWrite,
                MemoryMappedFileOptions.DelayAllocatePages, HandleInheritability.None);
            return new MappedMemory(file, true, capacity, MemoryMappedFileAccess.ReadWrite);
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
