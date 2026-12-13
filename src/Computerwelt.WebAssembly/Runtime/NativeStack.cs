// Copyright 2026 Curiosity GmbH
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Runtime.InteropServices;

namespace Wacs.Core.Runtime
{
    /// <summary>
    /// The calling thread's native stack: the range of addresses it may use. Live threads'
    /// stacks never overlap, so an address inside a live thread's range is on that thread's
    /// stack (<see cref="CompiledFrames.StackLow"/>).
    /// </summary>
    internal static partial class NativeStack
    {
        /// <summary>The calling thread's stack as [low, low + size), or false where it cannot be known.</summary>
        public static unsafe bool TryGetCurrent(out nuint low, out nuint size)
        {
            low = 0;
            size = 0;
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    // pthread_attr_t is 56 bytes on glibc x86-64, 64 on aarch64; musl's is smaller.
                    byte* attr = stackalloc byte[128];
                    if (pthread_getattr_np(pthread_self(), attr) != 0) return false;
                    try
                    {
                        nint addr;
                        nuint length;
                        if (pthread_attr_getstack(attr, &addr, &length) != 0) return false;
                        low = (nuint)addr;
                        size = length;
                    }
                    finally
                    {
                        pthread_attr_destroy(attr);
                    }
                }
                else if (OperatingSystem.IsWindows())
                {
                    nuint lo, hi;
                    GetCurrentThreadStackLimits(&lo, &hi);
                    low = lo;
                    size = hi - lo;
                }
                else if (OperatingSystem.IsMacOS())
                {
                    // The stack's address is its top: it grows down from there.
                    nint thread = pthread_self();
                    nuint top = (nuint)pthread_get_stackaddr_np(thread);
                    size = pthread_get_stacksize_np(thread);
                    low = top - size;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                low = size = 0;
                return false;
            }
            // Sanity: the range must hold this very frame.
            int probe = 0;
            nuint here = (nuint)(&probe);
            if (size == 0 || here - low >= size)
            {
                low = size = 0;
                return false;
            }
            return true;
        }

        /// <summary>Whether the calling thread's range is known and holds the caller's own frame.</summary>
        internal static unsafe bool HoldsCurrentFrame()
        {
            int local = 0;
            return TryGetCurrent(out nuint low, out nuint size) && (nuint)(&local) - low < size;
        }

        [LibraryImport("libc")]
        private static partial nint pthread_self();

        [LibraryImport("libc")]
        private static unsafe partial int pthread_getattr_np(nint thread, byte* attr);

        [LibraryImport("libc")]
        private static unsafe partial int pthread_attr_getstack(byte* attr, nint* addr, nuint* size);

        [LibraryImport("libc")]
        private static unsafe partial int pthread_attr_destroy(byte* attr);

        [LibraryImport("libc")]
        private static partial nint pthread_get_stackaddr_np(nint thread);

        [LibraryImport("libc")]
        private static partial nuint pthread_get_stacksize_np(nint thread);

        [LibraryImport("kernel32")]
        private static unsafe partial void GetCurrentThreadStackLimits(nuint* low, nuint* high);
    }
}
