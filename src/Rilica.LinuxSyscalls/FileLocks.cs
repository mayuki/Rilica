namespace Rilica.LinuxSyscalls;

/// <summary>
/// The locks that programs have on a file which is not the operating system's (<see cref="ProgramFileSystem"/>), as POSIX has them: a
/// program's own (<c>F_SETLK</c>), of which all its threads have the same, or an open file's (<c>F_OFD_SETLK</c>, <c>flock</c>).
/// </summary>
internal sealed class FileLocks
{
    private const short ForReading = 0, ForWriting = 1, Unlocked = 2;

    /// <summary>In place of a program's number where an open file has the lock.</summary>
    private const int OpenFile = -1;

    /// <param name="File">The open file, or null for a program.</param>
    private readonly record struct Owner(int Program, object? File);

    /// <param name="End">What is behind it, or the greatest number.</param>
    private readonly record struct Held(Owner Owner, long Start, long End, bool ForWriting)
    {
        public bool Overlaps(long start, long end) => Start < end && End > start;
    }

    /// <summary>No two of one owner overlap. It is at once the lock of all that is done with these.</summary>
    private readonly List<Held> _held = [];

    /// <summary>Does what <c>fcntl</c> asks for.</summary>
    /// <param name="file">The open file that it is asked of.</param>
    /// <param name="place">The place that the open file has.</param>
    /// <param name="length">How long the file is.</param>
    /// <param name="program">Whose lock it is, unless it is the open file's.</param>
    public long Ask(int command, ref HostKernel.FileLock asked, object file, FileAccess access, long place, long length, int program)
    {
        const int GetLock = 5, SetLockAndWait = 7, GetOpenFileLock = 36, SetOpenFileLockAndWait = 38;
        bool looks = command is GetLock or GetOpenFileLock;
        if (asked.Type is not (ForReading or ForWriting or Unlocked) || (looks && asked.Type == Unlocked) || (command >= GetOpenFileLock && asked.Process != 0))
        {
            return -(long)LinuxErrno.Invalid;
        }

        if (HostKernel.RangeOf(in asked, place, length, out long start, out long end) is not 0 and var wrong)
        {
            return wrong;
        }

        var owner = command <= SetLockAndWait ? new Owner(program, null) : new Owner(OpenFile, file);
        bool forWriting = asked.Type == ForWriting;
        if (looks)
        {
            Look(owner, start, end, forWriting, ref asked);
            return 0;
        }

        if (asked.Type == Unlocked)
        {
            End(owner, start, end);
            return 0;
        }

        return (access & (forWriting ? FileAccess.Write : FileAccess.Read)) == 0 ? -(long)LinuxErrno.BadDescriptor
            : Take(owner, start, end, forWriting, waits: command is SetLockAndWait or SetOpenFileLockAndWait);
    }

    /// <summary>Does what <c>flock</c> asks for, with the locks that are for that alone.</summary>
    public long AskWhole(int operation, object file)
    {
        const int Shared = 1, AtOnce = 4, Free = 8;
        var owner = new Owner(OpenFile, file);
        bool isFree = (operation & ~AtOnce) == Free, forWriting = (operation & ~AtOnce) != Shared;
        lock (_held)
        {
            // Who asks for the other kind has none from here on, also where it does not get that: two that have one for reading, and
            // both ask for one for writing, would wait for each other for ever
            if (isFree || _held.Exists(held => held.Owner == owner && held.ForWriting != forWriting))
            {
                End(owner, 0, long.MaxValue);
            }
        }

        return isFree ? 0 : Take(owner, 0, long.MaxValue, forWriting, waits: (operation & AtOnce) == 0);
    }

    /// <summary>Ends all that a program has here.</summary>
    public void EndOfProgram(int program) => End(new Owner(program, null), 0, long.MaxValue);

    /// <summary>Ends all that an open file has here.</summary>
    public void EndOfFile(object file) => End(new Owner(OpenFile, file), 0, long.MaxValue);

    private void Look(Owner owner, long start, long end, bool forWriting, ref HostKernel.FileLock asked)
    {
        lock (_held)
        {
            if (InTheWay(owner, start, end, forWriting) is not { } found)
            {
                asked.Type = Unlocked;
                return;
            }

            asked = new HostKernel.FileLock
            {
                Type = found.ForWriting ? ForWriting : ForReading,
                Start = found.Start,
                Length = found.End == long.MaxValue ? 0 : found.End - found.Start,
                Process = found.Owner.Program,
            };
        }
    }

    private Held? InTheWay(Owner owner, long start, long end, bool forWriting)
    {
        foreach (var held in _held)
        {
            if (held.Owner != owner && held.Overlaps(start, end) && (forWriting || held.ForWriting))
            {
                return held;
            }
        }

        return null;
    }

    private long Take(Owner owner, long start, long end, bool forWriting, bool waits)
    {
        // Asked for again and again: whoever has the lock may be a thread of the same program, and a signal ends the wait
        var delay = new SpinWait();
        while (true)
        {
            lock (_held)
            {
                if (InTheWay(owner, start, end, forWriting) is null)
                {
                    Cut(owner, start, end);

                    // (a program may lock a file piece by piece: what is beside each other is one)
                    foreach (var held in _held.FindAll(held => held.Owner == owner && held.ForWriting == forWriting && (held.End == start || held.Start == end)))
                    {
                        _held.Remove(held);
                        (start, end) = (Math.Min(start, held.Start), Math.Max(end, held.End));
                    }

                    _held.Add(new Held(owner, start, end, forWriting));
                    return 0;
                }
            }

            if (!waits)
            {
                return -(long)LinuxErrno.Again;
            }

            if (!SystemWait.GoesOn)
            {
                return -(long)LinuxErrno.Interrupted;
            }

            delay.SpinOnce(sleep1Threshold: 10);
        }
    }

    private void End(Owner owner, long start, long end)
    {
        lock (_held)
        {
            Cut(owner, start, end);
        }
    }

    /// <summary>Takes a range out of what somebody has.</summary>
    private void Cut(Owner owner, long start, long end)
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            var held = _held[i];
            if (held.Owner != owner || !held.Overlaps(start, end))
            {
                continue;
            }

            _held.RemoveAt(i);
            if (held.Start < start)
            {
                _held.Add(held with { End = start });
            }

            if (held.End > end)
            {
                _held.Add(held with { Start = end });
            }
        }
    }
}
