namespace Rilica.LinuxSyscalls;

/// <summary>
/// The one function a program with musl imports, as the static method it calls for its imports of the module
/// <c>env</c> (<c>rilica compile --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls</c>). The
/// thread's <see cref="LinuxSyscallHost"/> answers it.
/// </summary>
#pragma warning disable IDE1006 // The name is the import's
public static class SyscallImports
{
    /// <summary>
    /// A system call by its number on AArch64. What goes wrong is answered as Linux does: the negative of an error's
    /// number, also for an error of the host's own work (a file that is not there, a pointer outside the memory).
    /// </summary>
    public static long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f)
    {
        try
        {
            return LinuxSyscallHost.Current.SystemCall(n, a, b, c, d, e, f);
        }
        catch (Exception exception) when (LinuxSyscallHost.ErrnoOf(exception) is { } errno)
        {
            return -(long)errno;
        }
    }
}
