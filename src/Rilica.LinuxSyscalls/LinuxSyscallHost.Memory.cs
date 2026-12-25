namespace Rilica.LinuxSyscalls;

// The memory a program asks for: the break (brk), and pages of its own (mmap).
public sealed partial class LinuxSyscallHost
{
    private const long PageSize = ProgramMemory.PageSize;
    private const long MapShared = 1, MapPrivate = 2, MapFixed = 0x10, MapAnonymous = 0x20, MapFixedNoReplace = 0x100000;
    private const long AdviceDontNeed = 4;

    private long Map(long length, long flags)
    {
        if (length <= 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if ((flags & MapAnonymous) == 0 || (flags & (MapShared | MapPrivate)) != MapPrivate)
        {
            // Memory that is a file's, or another process's too
            return Error(LinuxErrno.NoDevice);
        }

        if ((flags & (MapFixed | MapFixedNoReplace)) != 0)
        {
            return Error(LinuxErrno.NotSupported);
        }

        return length <= long.MaxValue - PageSize && _memory.Map(ProgramMemory.PageUp(length)) is { } address
            ? address
            : Error(LinuxErrno.NoMemory);
    }

    private long Unmap(long address, long length)
    {
        if ((address & (PageSize - 1)) != 0 || address < 0 || length <= 0 || length > long.MaxValue - address - PageSize)
        {
            return Error(LinuxErrno.Invalid);
        }

        // (a range may hold pages that are not mapped; what is not this allocator's stays as it is)
        _memory.Unmap(address, ProgramMemory.PageUp(address + length));
        return 0;
    }

    private long Advise(long address, long length, long advice)
    {
        if (advice != AdviceDontNeed)
        {
            return 0;
        }

        // The one advice that a program sees the effect of: its pages are zero when it reads them again
        if ((address & (PageSize - 1)) != 0 || address < 0 || length < 0 || length > long.MaxValue - address - PageSize)
        {
            return Error(LinuxErrno.Invalid);
        }

        return Error(_memory.Clear(address, address + ProgramMemory.PageUp(length)));
    }
}
