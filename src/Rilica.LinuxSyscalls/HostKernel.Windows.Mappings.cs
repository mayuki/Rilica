using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Rilica.Runtime.WindowsFiles;

namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    /// <summary>
    /// Files mapped into memory. The calls are the kernel's own, below those of <c>CreateFileMapping</c>, for what those
    /// lack: pages for more than the file has yet, which become the file's when it has grown.
    /// </summary>
    private static partial class Windows
    {
        private const uint NoAccess = 1, ReadOnlyPages = 2, ReadWritePages = 4, CopyOnWritePages = 8;

        /// <summary>What a place in a file has to be a multiple of for Windows to map the file from there.</summary>
        private const long Granularity = 65536;

        /// <summary>Pages that are a file's.</summary>
        /// <param name="address">Where they begin.</param>
        /// <param name="section">What the pages are mapped from, as long as the file was when it was last looked at.</param>
        /// <param name="file">The file, which the program may have closed.</param>
        /// <param name="pages">What the pages are for before the program says otherwise.</param>
        private sealed class View(long address, nint section, SafeFileHandle file, FileKey key, long offset, long length, uint writable, uint pages) : IDisposable
        {
            /// <summary>
            /// What pages are for that the file does not have yet, which Windows can be told of no sooner: each from its place to
            /// that of the next.
            /// </summary>
            private List<(long Start, uint Pages)> _later = [(0, pages)];

            public long Address => address;
            public nint Section => section;
            public SafeFileHandle File => file;
            public FileKey Key => key;

            /// <summary>What pages that may be written to are for Windows: the file's, or copies once they are written to.</summary>
            public uint Writable => writable;

            /// <summary>How much there is of it to access.</summary>
            public long Accessible { get; private set; }

            public bool Grows => Accessible < length;

            public void SetFileSize(long size) => Accessible = Math.Min(ProgramMemory.PageUp(size) - offset, length);

            /// <summary>Keeps what a range of pages is for until the file has them.</summary>
            public void SetLater(long start, long end, uint pages)
            {
                uint after = _later.FindLast(part => part.Start <= end).Pages;
                _later = [.. _later.TakeWhile(part => part.Start < start), (start, pages), (end, after), .. _later.SkipWhile(part => part.Start <= end)];
                for (int i = _later.Count - 1; i > 0; i--)
                {
                    if (_later[i].Pages == _later[i - 1].Pages)
                    {
                        _later.RemoveAt(i);
                    }
                }
            }

            /// <summary>What the pages of a range are for once the file has them.</summary>
            public IEnumerable<(long Start, long End, uint Pages)> Later(long start, long end)
            {
                for (int i = 0; i < _later.Count; i++)
                {
                    long from = Math.Max(_later[i].Start, start), to = Math.Min(i + 1 < _later.Count ? _later[i + 1].Start : length, end);
                    if (from < to)
                    {
                        yield return (from, to, _later[i].Pages);
                    }
                }
            }

            public void Dispose()
            {
                file.Dispose();
                CloseHandle(section);
            }
        }

        /// <summary>By their addresses, and at once the lock of what is done with them.</summary>
        private static readonly SortedList<long, View> s_views = [];

        /// <summary>How many of them are for more than their files have.</summary>
        private static int s_growing;

        public static long Map(SafeFileHandle file, ref long length, int protection, bool shared, long offset, out long before)
        {
            const uint Query = 1, MayWrite = 2, MayRead = 4, MayExtend = 0x10, Commit = 0x8000000, Reserve = 0x2000;
            const long LargestAddress = 1L << 47;
            const int AccessDenied = unchecked((int)0xc0000022), ThisProcess = -1, NotInherited = 2;
            bool writes = (protection & 2) != 0;
            before = 0;
            if (length > LargestAddress - offset)
            {
                return -(long)LinuxErrno.NoMemory;
            }

            if (!TryGetKey(file, out var key) || !GetFileInformation(file, StandardInformation, out Standard standard, (uint)sizeof(Standard)))
            {
                return LastError();
            }

            if (standard.Size == 0)
            {
                // (where Linux has pages that become the file's later)
                return -(long)LinuxErrno.Invalid;
            }

            // From a place that the file has: what the program asks for may begin after the file's end
            long from = Math.Min(offset, standard.Size - 1) / Granularity * Granularity;
            before = offset - from;
            long whole = length + before;

            nint section;
            int status;
            uint writable = shared ? ReadWritePages : CopyOnWritePages, access = writable;
            if (shared)
            {
                status = NtCreateSection(out section, Query | MayRead | MayWrite | MayExtend, 0, null, ReadWritePages, Commit, file);
                if (status == AccessDenied && !writes)
                {
                    access = ReadOnlyPages;
                    status = NtCreateSection(out section, Query | MayRead, 0, null, ReadOnlyPages, Commit, file);
                }
            }
            else
            {
                status = NtCreateSection(out section, Query | MayRead, 0, null, CopyOnWritePages, Commit, file);
            }

            if (status < 0)
            {
                return ErrorOf(status);
            }

            // Only what can be written to the file can be mapped before the file has it: of the others there is as much
            // as the file has now
            bool mayGrow = access == ReadWritePages;
            if (!mayGrow)
            {
                whole = Math.Min(whole, ProgramMemory.PageUp(standard.Size) - from);
                if (whole <= before)
                {
                    CloseHandle(section);
                    return -(long)LinuxErrno.Invalid;
                }
            }

            void* address = null;
            // (what the file has of its last page, since a view may be no longer than what it is of; the rest of the page is there)
            nuint size = (nuint)(mayGrow ? whole : Math.Min(whole, standard.Size - from));
            status = NtMapViewOfSection(section, ThisProcess, &address, 0, 0, &from, &size, NotInherited, mayGrow ? Reserve : 0, access);
            if (status < 0)
            {
                CloseHandle(section);
                return ErrorOf(status);
            }

            const uint SameAccess = 2;
            if (!DuplicateHandle(ThisProcess, file, ThisProcess, out var duplicate, 0, false, SameAccess))
            {
                long error = LastError();
                NtUnmapViewOfSection(ThisProcess, address);
                CloseHandle(section);
                return error;
            }

            var view = new View((long)address, section, duplicate, key, from, whole, access == ReadOnlyPages ? ReadOnlyPages : writable, access);
            view.SetFileSize(standard.Size);
            lock (s_views)
            {
                s_views.Add(view.Address, view);
                s_growing += view.Grows ? 1 : 0;
            }

            if (access != ReadOnlyPages && !writes || (protection & 3) == 0)
            {
                Protect(view.Address, whole, protection);
            }

            length = whole - before;
            return view.Address + before;
        }

        /// <summary>Gives back pages of a file, all of those that <see cref="Map"/> mapped, by where they begin.</summary>
        public static void Unmap(long address)
        {
            lock (s_views)
            {
                if (s_views.Remove(address, out var view))
                {
                    s_growing -= view.Grows ? 1 : 0;
                    NtUnmapViewOfSection(-1, (void*)address);
                    view.Dispose();
                }
            }
        }

        /// <summary>The pages that hold an address, and how many of a range from there can be accessed.</summary>
        private static View? Find(long address, ref long length)
        {
            int low = 0, high = s_views.Count;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                (low, high) = s_views.GetKeyAtIndex(middle) <= address ? (middle + 1, high) : (low, middle);
            }

            if (low == 0)
            {
                return null;
            }

            var view = s_views.GetValueAtIndex(low - 1);
            length = Math.Clamp(view.Address + view.Accessible - address, 0, length);
            return view;
        }

        public static long Protect(long address, long length, int protection)
        {
            lock (s_views)
            {
                long accessible = length;
                if (Find(address, ref accessible) is not { } view)
                {
                    return -(long)LinuxErrno.NoMemory;
                }

                uint pages = (protection & 2) != 0 ? view.Writable : (protection & 1) != 0 ? ReadOnlyPages : NoAccess;
                if ((protection & 2) != 0 && view.Writable == ReadOnlyPages)
                {
                    return -(long)LinuxErrno.Access;
                }

                if (accessible < length)
                {
                    long start = address - view.Address;
                    view.SetLater(start + accessible, start + length, pages);
                }

                return accessible == 0 || VirtualProtect((void*)address, (nuint)accessible, pages, out _) ? 0 : LastError();
            }
        }

        public static long Synchronize(long address, long length, int flags)
        {
            const int Synchronous = 4, MayNotWrite = 5;
            lock (s_views)
            {
                if (Find(address, ref length) is not { } view)
                {
                    return -(long)LinuxErrno.NoMemory;
                }

                if (length == 0)
                {
                    return 0;
                }

                if (!FlushViewOfFile((void*)address, (nuint)length))
                {
                    return LastError();
                }

                // (through a file that is not open for writing nothing was written)
                return (flags & Synchronous) == 0 || FlushFileBuffers(view.File) || Marshal.GetLastPInvokeError() == MayNotWrite ? 0 : LastError();
            }
        }

        /// <summary>Has the pages that the program has copies of, for it wrote to them, be the file's again.</summary>
        public static long DropPages(long address, long length)
        {
            const uint AsTheFileHasThem = 0x80000000;
            lock (s_views)
            {
                if (Find(address, ref length) is not { } view)
                {
                    return -(long)LinuxErrno.NoMemory;
                }

                for (long end = address + length; view.Writable == CopyOnWritePages && address < end;)
                {
                    if (VirtualQuery((void*)address, out var region, (nuint)sizeof(Region)) == 0)
                    {
                        return LastError();
                    }

                    // (a page that was written to is one like any other, which is not copied any more)
                    long next = Math.Min(region.Base + region.Size, end);
                    uint pages = region.Protection is ReadOnlyPages or NoAccess ? region.Protection : CopyOnWritePages;
                    if (!VirtualProtect((void*)address, (nuint)(next - address), pages | AsTheFileHasThem, out _))
                    {
                        return LastError();
                    }

                    address = next;
                }

                return 0;
            }
        }

        /// <summary>
        /// Has the pages that were mapped before the file had them be the file's once it does. Linux does so by itself;
        /// here it is done after what this process does to a file's length, and when a program asks for the length, which
        /// is how it learns that another process has added to a file.
        /// </summary>
        public static void FollowGrowth(SafeFileHandle file)
        {
            if (Volatile.Read(ref s_growing) == 0 || !TryGetKey(file, out var key))
            {
                return;
            }

            lock (s_views)
            {
                foreach (var view in s_views.Values)
                {
                    long before = view.Accessible;
                    if (!view.Grows || view.Key != key || !GetFileInformation(file, StandardInformation, out Standard standard, (uint)sizeof(Standard)))
                    {
                        continue;
                    }

                    // (to what the file has and no more: the call would make the file longer)
                    long size = standard.Size;
                    if (NtExtendSection(view.Section, &size) < 0)
                    {
                        continue;
                    }

                    view.SetFileSize(size);
                    s_growing -= view.Grows ? 0 : 1;
                    foreach (var (start, end, pages) in view.Later(before, view.Accessible))
                    {
                        if (pages != ReadWritePages)
                        {
                            VirtualProtect((void*)(view.Address + start), (nuint)(end - start), pages, out _);
                        }
                    }
                }
            }
        }

        /// <summary><c>MEMORY_BASIC_INFORMATION</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Region
        {
            public nint Base, AllocationBase;
            public uint AllocationProtection;
            public nint Size;
            public uint State, Protection, Kind;
        }

        [LibraryImport("ntdll")]
        private static partial int NtCreateSection(
            out nint section, uint access, nint attributes, long* size, uint protection, uint attributesOfPages, SafeFileHandle file);

        [LibraryImport("ntdll")]
        private static partial int NtMapViewOfSection(
            nint section, nint process, void** address, nuint zeroBits, nuint committed, long* offset, nuint* size, int inherit, uint kind, uint protection);

        [LibraryImport("ntdll")]
        private static partial int NtUnmapViewOfSection(nint process, void* address);

        [LibraryImport("ntdll")]
        private static partial int NtExtendSection(nint section, long* size);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool VirtualProtect(void* address, nuint length, uint protection, out uint before);

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial nuint VirtualQuery(void* address, out Region region, nuint size);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool FlushViewOfFile(void* address, nuint length);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool FlushFileBuffers(SafeFileHandle file);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DuplicateHandle(
            nint process, SafeFileHandle file, nint ofProcess, out SafeFileHandle duplicate, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }
}
