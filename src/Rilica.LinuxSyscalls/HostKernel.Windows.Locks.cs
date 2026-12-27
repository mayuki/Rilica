using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Rilica.Runtime.WindowsFiles;

namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    /// <summary>
    /// The locks of <c>fcntl</c> and of <c>flock</c>, made of those of <c>LockFileEx</c>. Those of <c>fcntl</c> are at the
    /// same places of the file, so that programs of Windows' own see them: a database that both have open is safe if
    /// both lock the same bytes.
    /// </summary>
    /// <remarks>
    /// Windows' locks are each the one of a handle and of the very range that was locked, where those of POSIX are the
    /// process's, and a new one takes the place of what the process had in its range. So what the process has is kept
    /// here, and of the handles of a file that a process has open, one has all the locks of the process: the first that
    /// was locked by. Each program that an application runs (<see cref="HostedProgram"/>) is like a process of its own in this.
    /// <para>
    /// Two things remain that a program can see. Windows refuses to read and write what another handle has locked (and
    /// to write what is locked for reading), where POSIX's locks are for those who ask. And a lock that is held cannot
    /// be made one for writing, nor one for writing be made smaller, without giving it back for a moment; where another
    /// process gets it then, the call waits until the lock is had again. It does so as one that waits for any lock: other
    /// threads go on with theirs, one of which that other process may wait for in turn.
    /// </para>
    /// </remarks>
    private static partial class Windows
    {
        private const short ForReading = 0, ForWriting = 1, Unlocked = 2;

        /// <summary>A range that is locked as one, which Windows takes back as one only.</summary>
        /// <param name="IsLost">
        /// Whether Windows does not have it so for now: it was given back for a moment, and another process has it since.
        /// </param>
        private readonly record struct Range(long Start, long End, bool ForWriting, bool IsLost = false)
        {
            public bool Overlaps(long start, long end) => Start < end && End > start;
        }

        /// <summary>In place of a program's number, for the locks of an open file (<c>F_OFD_SETLK</c>). It is what Linux tells of these.</summary>
        private const int OpenFile = -1;

        /// <summary>Who has locks on a file: a program by its number, or one of the open files.</summary>
        private sealed class Owner(SafeFileHandle handle, int program)
        {
            /// <summary>What Windows knows the locks by.</summary>
            public SafeFileHandle Handle => handle;
            public int Program => program;

            /// <summary>No two of them overlap.</summary>
            public List<Range> Ranges { get; } = [];
        }

        /// <summary>The files with locks of this process, and at once the lock of all that is done with these.</summary>
        private static readonly Dictionary<FileKey, List<Owner>> s_owners = [];

        public static long Lock(SafeFileHandle file, int command, ref FileLock asked, int program)
        {
            const int GetLock = 5, SetLockAndWait = 7, GetOpenFileLock = 36, SetOpenFileLockAndWait = 38;
            const uint MayRead = 1, MayWrite = 2;
            if (asked.Type is not (ForReading or ForWriting or Unlocked))
            {
                return -(long)LinuxErrno.Invalid;
            }

            if (!TryGetKey(file, out var key))
            {
                return LastError();
            }

            if (OriginOf(file, asked.Whence, out long place) is not 0 and var error)
            {
                return error;
            }

            if (RangeOf(in asked, place, out long start, out long end) is not 0 and var wrong)
            {
                return wrong;
            }

            program = command <= SetLockAndWait ? program : OpenFile;
            if (command is GetLock or GetOpenFileLock)
            {
                return Look(file, key, program, start, end, ref asked);
            }

            if (asked.Type != Unlocked && (AccessOf(file) & (asked.Type == ForWriting ? MayWrite : MayRead)) == 0)
            {
                return -(long)LinuxErrno.BadDescriptor;
            }

            return Set(file, key, program, start, end, asked.Type, waits: command is SetLockAndWait or SetOpenFileLockAndWait);
        }

        /// <summary>
        /// The locks of <c>flock</c>: one of an open file at a place that no file reaches and no program names
        /// (2<sup>63</sup>), so that they are in the way of nothing but each other. Programs of Windows' own know nothing
        /// of them, but for one that locks all that there can be of a file.
        /// </summary>
        public static long LockWhole(SafeFileHandle file, int operation)
        {
            const int Shared = 1, AtOnce = 4, Free = 8;
            const long Start = long.MinValue;
            if (!TryGetKey(file, out var key))
            {
                return LastError();
            }

            short type = (operation & ~AtOnce) switch { Shared => ForReading, Free => Unlocked, _ => ForWriting };
            return Set(file, key, OpenFile, Start, Start + 1, type, waits: (operation & AtOnce) == 0);
        }

        private static long Set(SafeFileHandle file, in FileKey key, int program, long start, long end, short type, bool waits)
        {
            // Asked for again and again, and not waited for by Windows: that would keep all else that is done with the
            // handle waiting too, so that no thread could give back what this one waits for
            var delay = new SpinWait();
            var lost = new List<Range>();
            long? result = null;
            while (true)
            {
                lock (s_owners)
                {
                    if (result is null)
                    {
                        if (file.IsClosed)
                        {
                            return -(long)LinuxErrno.BadDescriptor;
                        }

                        long answer = Set(file, key, program, start, end, type, lost);
                        result = answer != -(long)LinuxErrno.Again || !waits ? answer : null;
                    }

                    // (what another call has lost is waited for there)
                    if (result is not null && (lost.Count == 0 || Find(OwnersOf(key), file, program) is not { } own
                        || TakeLost(own, range => lost.Exists(other => range.Overlaps(other.Start, other.End)))))
                    {
                        return result.Value;
                    }
                }

                if (result is null && !SystemWait.GoesOn)
                {
                    result = -(long)LinuxErrno.Interrupted;
                    continue;
                }

                delay.SpinOnce(sleep1Threshold: 10);
            }
        }

        /// <summary>What a program means by <see cref="FileLock.Whence"/>.</summary>
        private static long OriginOf(SafeFileHandle file, short whence, out long place)
        {
            place = 0;
            if (whence == AtPlace)
            {
                place = Math.Max(Seek(file, 0, FromHere), 0);
            }
            else if (whence == AtEnd)
            {
                if (!GetFileInformation(file, StandardInformation, out Standard standard, (uint)sizeof(Standard)))
                {
                    return LastError();
                }

                place = standard.Size;
            }

            return 0;
        }

        /// <summary>Tells of a lock that is in the way of one.</summary>
        private static long Look(SafeFileHandle file, in FileKey key, int program, long start, long end, ref FileLock asked)
        {
            bool forWriting = asked.Type == ForWriting;
            if (asked.Type == Unlocked)
            {
                return -(long)LinuxErrno.Invalid;
            }

            lock (s_owners)
            {
                var owners = OwnersOf(key);
                var own = Find(owners, file, program);
                if (InTheWay(owners, own, start, end, forWriting) is var (owner, found))
                {
                    asked = new FileLock
                    {
                        Type = found.ForWriting ? ForWriting : ForReading,
                        Start = found.Start,
                        Length = found.End == long.MaxValue ? 0 : found.End - found.Start,
                        Process = owner.Program,
                    };
                    return 0;
                }

                // Windows tells nothing of its locks but whether one can be had: whose it is remains unknown, and of
                // the range what was asked for. (Where the process may read itself, that others do too cannot be told)
                foreach (var (from, to) in Without(own?.Ranges.FindAll(static range => !range.IsLost) ?? [], start, end))
                {
                    if (TryTake(file, new Range(from, to, forWriting)) is var error && error == 0)
                    {
                        GiveBack(file, new Range(from, to, forWriting));
                        continue;
                    }

                    if (error != LinuxErrno.Again)
                    {
                        return -(long)error;
                    }

                    var shared = new Range(from, to, ForWriting: false);
                    bool isShared = forWriting && TryTake(file, shared) == 0;
                    if (isShared)
                    {
                        GiveBack(file, shared);
                    }

                    asked = new FileLock
                    {
                        Type = isShared ? ForReading : ForWriting,
                        Start = from,
                        Length = to == long.MaxValue ? 0 : to - from,
                        Process = -1,
                    };
                    return 0;
                }
            }

            asked.Type = Unlocked;
            return 0;
        }

        /// <summary>
        /// Who has locks on a file. One whose handle is closed has none any more, for Windows ended them with it: a thread may
        /// have got them while another closed the handle.
        /// </summary>
        private static List<Owner> OwnersOf(in FileKey key)
        {
            var owners = s_owners.GetValueOrDefault(key) ?? [];
            if (owners.RemoveAll(static owner => owner.Handle.IsClosed) > 0 && owners.Count == 0)
            {
                s_owners.Remove(key);
            }

            return owners;
        }

        private static Owner? Find(List<Owner> owners, SafeFileHandle file, int program) =>
            owners.Find(owner => owner.Program == program && (program != OpenFile || owner.Handle == file));

        private static (Owner, Range)? InTheWay(List<Owner> owners, Owner? own, long start, long end, bool forWriting)
        {
            foreach (var owner in owners)
            {
                foreach (var range in owner == own ? [] : owner.Ranges)
                {
                    if (range.Overlaps(start, end) && (forWriting || range.ForWriting))
                    {
                        return (owner, range);
                    }
                }
            }

            return null;
        }

        /// <summary>What of a range none of others covers.</summary>
        private static List<(long Start, long End)> Without(List<Range> ranges, long start, long end)
        {
            var left = new List<(long, long)>();
            foreach (var range in ranges.Where(range => range.Overlaps(start, end)).OrderBy(static range => range.Start))
            {
                if (range.Start > start)
                {
                    left.Add((start, range.Start));
                }

                start = Math.Max(start, range.End);
            }

            if (start < end)
            {
                left.Add((start, end));
            }

            return left;
        }

        /// <param name="lost">Gets what the process is to have, and another process got while it was given back.</param>
        private static long Set(SafeFileHandle file, in FileKey key, int program, long start, long end, short type, List<Range> lost)
        {
            var owners = OwnersOf(key);
            var own = Find(owners, file, program);
            if (type == Unlocked)
            {
                if (own is not null)
                {
                    foreach (var range in own.Ranges.FindAll(range => range.Overlaps(start, end)))
                    {
                        Shrink(own, range, start, end, lost);
                    }

                    Keep(key, owners, own);
                }

                return 0;
            }

            bool forWriting = type == ForWriting;
            if (InTheWay(owners, own, start, end, forWriting) is not null)
            {
                return -(long)LinuxErrno.Again;
            }

            // (kept once it has something: the handle may be closed by now, which is an exception)
            own ??= new Owner(file, program);
            var error = Take(own, start, end, forWriting, lost);
            Keep(key, owners, own);
            return -(long)error;
        }

        /// <summary>Keeps who has locks on a file, and forgets who has none.</summary>
        private static void Keep(in FileKey key, List<Owner> owners, Owner own)
        {
            owners.Remove(own);
            if (own.Ranges.Count > 0)
            {
                owners.Add(own);
            }

            if (owners.Count > 0)
            {
                s_owners[key] = owners;
            }
            else
            {
                s_owners.Remove(key);
            }
        }

        /// <summary>Has an owner have a range for one thing: all of it, or nothing is changed.</summary>
        private static LinuxErrno Take(Owner own, long start, long end, bool forWriting, List<Range> lost)
        {
            if (!TakeLost(own, range => range.Overlaps(start, end)))
            {
                return LinuxErrno.Again;
            }

            // First what it has nothing of, since that may be refused
            var taken = new List<Range>();
            LinuxErrno error = LinuxErrno.None;
            foreach (var (from, to) in Without(own.Ranges, start, end))
            {
                var range = new Range(from, to, forWriting);
                error = TryTake(own.Handle, range);
                if (error != LinuxErrno.None)
                {
                    break;
                }

                taken.Add(range);
            }

            var changed = new List<(Range Before, Range After)>();
            foreach (var range in error != LinuxErrno.None ? [] : own.Ranges.FindAll(range => range.ForWriting != forWriting && range.Overlaps(start, end)))
            {
                var part = new Range(Math.Max(range.Start, start), Math.Min(range.End, end), forWriting);
                if (!forWriting)
                {
                    // (who may write is given the lock for reading beside it, and gives back the other then)
                    part = TakeAgain(own, part, lost);
                    Shrink(own, range, start, end, lost);
                    own.Ranges.Add(part);
                    continue;
                }

                Shrink(own, range, start, end, lost);
                error = TryTake(own.Handle, part);
                if (error != LinuxErrno.None)
                {
                    own.Ranges.Add(TakeAgain(own, part with { ForWriting = false }, lost));
                    break;
                }

                own.Ranges.Add(part);
                changed.Add((part with { ForWriting = false }, part));
            }

            if (error == LinuxErrno.None)
            {
                own.Ranges.AddRange(taken);
                return error;
            }

            taken.ForEach(range => GiveBack(own.Handle, range));
            foreach (var (before, after) in changed)
            {
                var again = TakeAgain(own, before, lost);
                GiveBack(own.Handle, after);
                own.Ranges.Remove(after);
                own.Ranges.Add(again);
            }

            return error;
        }

        /// <summary>Has an owner keep of a range what is not in another.</summary>
        private static void Shrink(Owner own, Range range, long start, long end, List<Range> lost)
        {
            var left = new List<Range>();
            if (range.Start < start)
            {
                left.Add(range with { End = start });
            }

            if (range.End > end)
            {
                left.Add(range with { Start = end });
            }

            // (Windows gives nobody a range for writing twice, and one for reading any time)
            if (range.ForWriting)
            {
                GiveBack(own.Handle, range);
            }

            left = left.ConvertAll(part => part.IsLost ? part : TakeAgain(own, part, lost));
            if (!range.ForWriting)
            {
                GiveBack(own.Handle, range);
            }

            own.Ranges.Remove(range);
            own.Ranges.AddRange(left);
        }

        /// <summary>
        /// Ends all that the program has locked of a file one of whose descriptors is closed, as POSIX has it, and what the
        /// open file has locked, unless it stays open.
        /// </summary>
        public static void EndLocks(SafeFileHandle file, bool staysOpen, int program)
        {
            lock (s_owners)
            {
                if (s_owners.Count == 0 || !TryGetKey(file, out var key))
                {
                    return;
                }

                var owners = OwnersOf(key);
                foreach (var owner in owners.FindAll(owner => owner.Program == program || (!staysOpen && owner.Handle == file)))
                {
                    End(key, owners, owner);
                }
            }
        }

        /// <inheritdoc cref="HostKernel.EndLocks(int)"/>
        public static void EndLocks(int program)
        {
            lock (s_owners)
            {
                foreach (var key in s_owners.Keys.ToArray())
                {
                    var owners = OwnersOf(key);
                    foreach (var owner in owners.FindAll(owner => owner.Program == program))
                    {
                        End(key, owners, owner);
                    }
                }
            }
        }

        private static void End(in FileKey key, List<Owner> owners, Owner owner)
        {
            owner.Ranges.ForEach(range => GiveBack(owner.Handle, range));
            owner.Ranges.Clear();
            Keep(key, owners, owner);
        }

        /// <summary>Locks a range that is an owner's to have: where another process was there first, it is lost for now.</summary>
        private static Range TakeAgain(Owner own, Range range, List<Range> lost)
        {
            if (TryTake(own.Handle, range) == LinuxErrno.Again)
            {
                range = range with { IsLost = true };
                lost.Add(range);
            }

            return range;
        }

        /// <summary>Locks again what is lost of some of an owner's ranges, and tells whether none of them is lost any more.</summary>
        private static bool TakeLost(Owner own, Predicate<Range> isAsked)
        {
            bool isWhole = true;
            for (int i = 0; i < own.Ranges.Count; i++)
            {
                if (own.Ranges[i] is { IsLost: true } range && isAsked(range))
                {
                    var again = range with { IsLost = false };
                    if (TryTake(own.Handle, again) == LinuxErrno.Again)
                    {
                        isWhole = false;
                        continue;
                    }

                    own.Ranges[i] = again;
                }
            }

            return isWhole;
        }

        private static LinuxErrno TryTake(SafeFileHandle file, Range range)
        {
            const uint FailImmediately = 1, Exclusive = 2;
            const int LockViolation = 33, Pending = 997;
            var (overlapped, length) = PlaceOf(range);
            if (LockFileEx(file, FailImmediately | (range.ForWriting ? Exclusive : 0), 0, (uint)length, (uint)(length >> 32), ref overlapped))
            {
                return LinuxErrno.None;
            }

            int error = Marshal.GetLastPInvokeError();
            return error is LockViolation or Pending ? LinuxErrno.Again : ErrnoOf(error);
        }

        private static void GiveBack(SafeFileHandle file, Range range)
        {
            if (range.IsLost)
            {
                return;
            }

            var (overlapped, length) = PlaceOf(range);
            bool wasLocked = UnlockFileEx(file, 0, (uint)length, (uint)(length >> 32), ref overlapped);
            Debug.Assert(wasLocked, $"{range} was not locked ({Marshal.GetLastPInvokeError()})");
        }

        private static (Overlapped, long Length) PlaceOf(Range range) => (new Overlapped { Offset = range.Start }, range.End - range.Start);

        /// <summary><c>OVERLAPPED</c>, of which a lock or a write has its place.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Overlapped
        {
            public nint Internal, InternalHigh;
            public long Offset;
            public nint Event;
        }

        /// <summary>What a file is open for: the bits <c>FILE_READ_DATA</c> and <c>FILE_WRITE_DATA</c>.</summary>
        private static uint AccessOf(SafeFileHandle file)
        {
            const int AccessInformation = 8;
            return NtQueryInformationFile(file, out _, out uint access, sizeof(uint), AccessInformation) >= 0 ? access : 0;
        }

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool LockFileEx(SafeFileHandle file, uint flags, uint reserved, uint lengthLow, uint lengthHigh, ref Overlapped at);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UnlockFileEx(SafeFileHandle file, uint reserved, uint lengthLow, uint lengthHigh, ref Overlapped at);

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatus
        {
            public nint Status, Information;
        }

        [LibraryImport("ntdll")]
        private static partial int NtQueryInformationFile(SafeFileHandle file, out IoStatus status, out uint information, uint length, int kind);
    }
}
