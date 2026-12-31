using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

internal static partial class HostKernel
{
    /// <summary>
    /// The locks of <c>fcntl</c> on Linux and macOS, of a program that is one of several in the process (<see cref="HostedProgram"/>).
    /// To the system such locks are the process's: it would keep no two programs apart, and end the locks of all as one closes the
    /// file. So they are those of an open file here (<c>F_OFD_SETLK</c>), which are in the way of all others in and outside of the
    /// process, and of the files that a program has open of one, the first that it locks by has them all.
    /// </summary>
    private static class ProgramLocks
    {
        private const short ForReading = 0, ForWriting = 1, Unlocked = 2;

        private readonly record struct Range(long Start, long End, short Type)
        {
            public bool Overlaps(Range other) => Start < other.End && End > other.Start;
        }

        /// <summary>What a program has locked of a file.</summary>
        private sealed class Owner(int program, SafeFileHandle handle)
        {
            public int Program => program;

            /// <summary>What the system knows the locks by.</summary>
            public SafeFileHandle Handle { get; set; } = handle;

            /// <summary>No two of them overlap.</summary>
            public List<Range> Ranges { get; } = [];
        }

        /// <summary>The files with locks of programs, by the device and the number, and at once the lock of all that is done with these.</summary>
        private static readonly Dictionary<(uint, uint, long), List<Owner>> s_owners = [];

        public static long Lock(SafeFileHandle file, int command, ref FileLock asked, int program)
        {
            const int GetLock = 5, SetLockAndWait = 7;
            if (asked.Type is not (ForReading or ForWriting or Unlocked) || (command == GetLock && asked.Type == Unlocked))
            {
                return -(long)LinuxErrno.Invalid;
            }

            // (from the place in this file: the one that has the locks may be at another)
            FileStatus status = default;
            if (asked.Whence == AtEnd && GetStatus(file, out status) is not 0 and var error)
            {
                return error;
            }

            long place = asked.Whence switch { AtPlace => Math.Max(Seek(file, 0, FromHere), 0), AtEnd => status.Size, _ => 0 };
            if (RangeOf(in asked, place, out long start, out long end) is not 0 and var wrong)
            {
                return wrong;
            }

            // Asked for again and again, as on Windows: while the system waited for a lock, nothing could be done about the program's
            // others, one of which may have to be given back for it
            var range = new Range(start, end, asked.Type);
            var delay = new SpinWait();
            while (true)
            {
                lock (s_owners)
                {
                    if (file.IsClosed)
                    {
                        return -(long)LinuxErrno.BadDescriptor;
                    }

                    long result = !TryGetKey(file, out var key, out long failure) ? failure
                        : command == GetLock ? Look(file, OwnersOf(key), program, range, ref asked)
                        : Set(file, key, program, range);
                    if (result != -(long)LinuxErrno.Again || command != SetLockAndWait)
                    {
                        return result;
                    }
                }

                if (!SystemWait.GoesOn)
                {
                    return -(long)LinuxErrno.Interrupted;
                }

                delay.SpinOnce(sleep1Threshold: 10);
            }
        }

        /// <inheritdoc cref="HostKernel.EndLocks(SafeFileHandle, bool, int)"/>
        public static void EndLocks(SafeFileHandle file, int program)
        {
            lock (s_owners)
            {
                if (s_owners.Count == 0 || !TryGetKey(file, out var key, out _))
                {
                    return;
                }

                var owners = OwnersOf(key);
                if (owners.Find(owner => owner.Program == program) is { } own)
                {
                    End(owners, own);
                    Keep(key, owners, own);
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
                    foreach (var own in owners.FindAll(owner => owner.Program == program))
                    {
                        End(owners, own);
                        Keep(key, owners, own);
                    }
                }
            }
        }

        /// <summary>
        /// Gives back all that a program has locked of a file. (That the file is closed would do it as well, but for a process that is
        /// being started at the moment, which has all files of this one open for a while.)
        /// </summary>
        private static void End(List<Owner> owners, Owner own)
        {
            Unlock(owners, own, own.Handle, new Range(0, long.MaxValue, Unlocked));
            own.Ranges.Clear();
        }

        /// <summary>
        /// Gives a range back by an open file, but for what other programs have locked by the same one: a program that another one starts
        /// has its files, and to the system the locks of both are of one owner.
        /// </summary>
        private static long Unlock(List<Owner> owners, Owner own, SafeFileHandle file, Range range)
        {
            var left = new List<Range> { range };
            foreach (var held in owners.Where(owner => owner != own && owner.Handle == file).SelectMany(static owner => owner.Ranges))
            {
                left = [.. left.SelectMany(one => !one.Overlaps(held) ? [one] : (Range[])[one with { End = held.Start }, one with { Start = held.End }])
                    .Where(static one => one.Start < one.End)];
            }

            long result = 0;
            foreach (var one in left)
            {
                result = result != 0 ? result : Ask(file, one);
            }

            return result;
        }

        /// <summary>
        /// The first that another program has locked which keeps one from a range, or null. The system would not know of it where both have one open
        /// file.
        /// </summary>
        private static Range? FindInTheWay(Owner other, int program, Range range)
        {
            Range? found = null;
            foreach (var held in other.Program == program ? [] : other.Ranges)
            {
                if (held.Overlaps(range) && (held.Type == ForWriting || range.Type == ForWriting) && !(found?.Start < held.Start))
                {
                    found = held;
                }
            }

            return found;
        }

        private static bool TryGetKey(SafeFileHandle file, out (uint, uint, long) key, out long error)
        {
            error = GetStatus(file, out var status);
            key = (status.DeviceMajor, status.DeviceMinor, status.Number);
            return error == 0;
        }

        /// <summary>Who has locks on a file. One whose file is closed has none any more: a thread may have got them while another closed it.</summary>
        private static List<Owner> OwnersOf((uint, uint, long) key)
        {
            var owners = s_owners.GetValueOrDefault(key) ?? [];
            if (owners.RemoveAll(static owner => owner.Handle.IsClosed) > 0 && owners.Count == 0)
            {
                s_owners.Remove(key);
            }

            return owners;
        }

        /// <summary>Keeps who has locks on a file, and forgets who has none.</summary>
        private static void Keep((uint, uint, long) key, List<Owner> owners, Owner own)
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

        private static long Set(SafeFileHandle file, (uint, uint, long) key, int program, Range range)
        {
            var owners = OwnersOf(key);
            var own = owners.Find(owner => owner.Program == program);
            if (range.Type == Unlocked)
            {
                if (own is null)
                {
                    return 0;
                }
            }
            else
            {
                // The program may do by this file what it asks for, which need not be so by the one that has the locks
                var access = GetAccess(file);
                if (!Allows(access, range.Type))
                {
                    return -(long)LinuxErrno.BadDescriptor;
                }

                own ??= new Owner(program, file);
                if (!Allows(GetAccess(own.Handle), range.Type))
                {
                    if (range.Type == ForReading)
                    {
                        // (what is only for writing has a lock for that instead, which keeps out more than was asked for)
                        range = range with { Type = ForWriting };
                    }
                    else if (Move(owners, own, file, access) is not 0 and var wrong)
                    {
                        return wrong;
                    }
                }
            }

            if (range.Type != Unlocked && owners.Exists(owner => FindInTheWay(owner, program, range) is not null))
            {
                return -(long)LinuxErrno.Again;
            }

            long result = range.Type == Unlocked ? Unlock(owners, own, own.Handle, range) : Ask(own.Handle, range);
            if (result == 0)
            {
                Put(own.Ranges, range);
                Keep(key, owners, own);
            }

            return result;
        }

        private static bool Allows(FileAccess access, short type) => (access & (type == ForWriting ? FileAccess.Write : FileAccess.Read)) != 0;

        /// <summary>
        /// Has another file have the locks of a program: those of one that is only for reading, where one is to write. For a moment
        /// both have them, so nobody else can be faster.
        /// </summary>
        private static long Move(List<Owner> owners, Owner own, SafeFileHandle file, FileAccess access)
        {
            if (!Allows(access, ForReading))
            {
                return -(long)LinuxErrno.NoLocks;
            }

            foreach (var range in own.Ranges)
            {
                long result = Ask(file, range);
                if (result != 0)
                {
                    Unlock(owners, own, file, new Range(0, long.MaxValue, Unlocked));
                    return result;
                }
            }

            Unlock(owners, own, own.Handle, new Range(0, long.MaxValue, Unlocked));
            own.Handle = file;
            return 0;
        }

        /// <summary>Has one range take the place of what is in it.</summary>
        private static void Put(List<Range> ranges, Range put)
        {
            foreach (var range in ranges.FindAll(range => range.Overlaps(put)))
            {
                ranges.Remove(range);
                if (range.Start < put.Start)
                {
                    ranges.Add(range with { End = put.Start });
                }

                if (range.End > put.End)
                {
                    ranges.Add(range with { Start = put.End });
                }
            }

            if (put.Type == Unlocked)
            {
                return;
            }

            // (a program may lock a file piece by piece: what is beside each other is one, as it is to the system)
            foreach (var range in ranges.FindAll(range => range.Type == put.Type && (range.End == put.Start || range.Start == put.End)))
            {
                ranges.Remove(range);
                put = put with { Start = Math.Min(range.Start, put.Start), End = Math.Max(range.End, put.End) };
            }

            ranges.Add(put);
        }

        /// <summary>Tells of a lock that is in the way of one.</summary>
        private static long Look(SafeFileHandle file, List<Owner> owners, int program, Range range, ref FileLock asked)
        {
            const int GetOpenFileLock = 36;
            const int Nobody = -1;
            foreach (var other in owners)
            {
                if (FindInTheWay(other, program, range) is { } known)
                {
                    asked = LockOf(known);
                    asked.Process = other.Program;
                    return 0;
                }
            }

            var found = LockOf(range);
            long result = HostKernel.Lock(owners.Find(owner => owner.Program == program)?.Handle ?? file, GetOpenFileLock, ref found, Environment.ProcessId);
            if (result != 0)
            {
                return result;
            }

            if (found.Type != Unlocked && found.Process == Nobody)
            {
                // (the system knows no process for a lock of an open file, but it may be another program's of this one)
                var held = new Range(found.Start, found.Length == 0 ? long.MaxValue : found.Start + found.Length, found.Type);
                found.Process = owners.Find(owner => owner.Program != program && owner.Ranges.Exists(held.Overlaps))?.Program ?? Nobody;
            }

            asked = found;
            return 0;
        }

        /// <summary>Asks the system for a lock of an open file, or gives it back.</summary>
        private static long Ask(SafeFileHandle file, Range range)
        {
            const int SetOpenFileLock = 37;
            var asked = LockOf(range);
            return HostKernel.Lock(file, SetOpenFileLock, ref asked, Environment.ProcessId);
        }

        private static FileLock LockOf(Range range) =>
            new() { Type = range.Type, Start = range.Start, Length = range.End == long.MaxValue ? 0 : range.End - range.Start };
    }

    /// <summary>From where a range is meant (<c>l_whence</c>), but for the start of the file.</summary>
    private const short AtPlace = 1, AtEnd = 2;

    /// <param name="here">The place that the open file has.</param>
    /// <param name="length">How long the file is.</param>
    /// <inheritdoc cref="RangeOf(in FileLock, long, out long, out long)"/>
    public static long RangeOf(in FileLock asked, long here, long length, out long start, out long end) =>
        RangeOf(in asked, asked.Whence switch { AtPlace => here, AtEnd => length, _ => 0 }, out start, out end);

    /// <summary>The range of a file that a program means by a lock: from a place on, without an end where it has no length, or before there.</summary>
    /// <param name="place">What the program means by <see cref="FileLock.Whence"/>.</param>
    /// <param name="end">What is behind the range, or the greatest number.</param>
    private static long RangeOf(in FileLock asked, long place, out long start, out long end)
    {
        (start, end) = (0, long.MaxValue);
        if (asked.Whence is not (0 or AtPlace or AtEnd))
        {
            return -(long)LinuxErrno.Invalid;
        }

        if (asked.Start > long.MaxValue - place)
        {
            return -(long)LinuxErrno.Overflow;
        }

        start = asked.Start + place;
        if (asked.Length < 0)
        {
            (start, end) = (unchecked(start + asked.Length), start);
        }
        else if (asked.Length > 0)
        {
            if (start > long.MaxValue - asked.Length)
            {
                return -(long)LinuxErrno.Overflow;
            }

            end = start + asked.Length;
        }

        return start >= 0 && start < end ? 0 : -(long)LinuxErrno.Invalid;
    }
}
