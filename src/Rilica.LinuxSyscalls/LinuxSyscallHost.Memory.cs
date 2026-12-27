namespace Rilica.LinuxSyscalls;

// The memory a program asks for: the break (brk), and pages of its own or of a file (mmap).
public sealed partial class LinuxSyscallHost
{
    private const long PageSize = ProgramMemory.PageSize;
    private const long MapShared = 1, MapPrivate = 2, MapKind = 0xf, MapFixed = 0x10, MapAnonymous = 0x20, MapFixedNoReplace = 0x100000;
    private const long AdviceDontNeed = 4;

    /// <summary>What a program may do with its memory: it runs none of it.</summary>
    private const long ProtectionReadWrite = 3;

    private long Map(long length, long protection, long flags, long descriptor, long offset)
    {
        if (length <= 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        bool isFile = (flags & MapAnonymous) == 0;
        long kind = flags & MapKind;
        if (isFile)
        {
            switch (Get(descriptor))
            {
                case null:
                    return Error(LinuxErrno.BadDescriptor);
                case not FileDescriptor:
                    return Error(LinuxErrno.NoDevice);
            }

            if (kind is not (MapShared or MapPrivate) || (offset & (PageSize - 1)) != 0)
            {
                return Error(LinuxErrno.Invalid);
            }
        }
        else if (kind != MapPrivate)
        {
            // Memory that is another process's too
            return Error(LinuxErrno.NoDevice);
        }

        if ((flags & (MapFixed | MapFixedNoReplace)) != 0)
        {
            return Error(LinuxErrno.NotSupported);
        }

        if (length > long.MaxValue - PageSize)
        {
            return Error(LinuxErrno.NoMemory);
        }

        if (isFile && offset < 0)
        {
            return Error(LinuxErrno.Overflow);
        }

        length = ProgramMemory.PageUp(length);
        return isFile
            ? _memory.MapFile(((FileDescriptor)Get(descriptor)!).Handle, length, (int)(protection & ProtectionReadWrite), kind == MapShared, offset)
            : _memory.Map(length) ?? Error(LinuxErrno.NoMemory);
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

    /// <summary>
    /// What the program says it does with a range of its memory. It counts for pages of a file, which are as they were
    /// asked for; all other memory can be read and written, whatever the program says of it.
    /// </summary>
    private long Protect(long address, long length, long protection) =>
        address < 0 || length < 0 || length > long.MaxValue - address - PageSize
            ? Error(LinuxErrno.NoMemory)
            : Error(_memory.Protect(address, ProgramMemory.PageUp(address + length), (int)(protection & ProtectionReadWrite)));

    /// <summary>Writes what the program changed in the pages of a file to where the file is kept: the file itself has it already.</summary>
    private long SynchronizeMemory(long address, long length, long flags)
    {
        const long Asynchronous = 1, Invalidate = 2, Synchronous = 4;
        if ((address & (PageSize - 1)) != 0 || (flags & ~(Asynchronous | Invalidate | Synchronous)) != 0
            || (flags & (Asynchronous | Synchronous)) == (Asynchronous | Synchronous))
        {
            return Error(LinuxErrno.Invalid);
        }

        return address < 0 || length < 0 || length > long.MaxValue - address - PageSize
            ? Error(LinuxErrno.NoMemory)
            : Error(_memory.Synchronize(address, address + ProgramMemory.PageUp(length), (int)flags));
    }
}
