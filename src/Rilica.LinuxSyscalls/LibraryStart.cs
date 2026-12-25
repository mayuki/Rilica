using System.Collections;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Starts a C library by itself, so that whoever uses it only calls its functions: <c>rilica compile
/// --address-model host --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls</c> has the assembly call this
/// before the first of its exports runs.
/// </summary>
/// <remarks>
/// The host of a thread goes before <see cref="LinuxSyscallHost.Default"/>. Where a program that runs inside
/// <see cref="LinuxSyscallHost.Run"/> or <see cref="LinuxSyscallHost.Enter"/> calls the caller's code, and that calls
/// a library, the library's host is to be the thread's for the time (<c>using (LinuxSyscallHost.Default!.Enter())</c>).
/// </remarks>
public static class LibraryStart
{
    private static readonly Lock s_lock = new();

    /// <summary>
    /// Starts a library with <see cref="LinuxSyscallHost.Default"/>, which every library of the process that is started
    /// so has then. Where the caller has set none, it is made here, and is the process that the library is in: its
    /// environment variables, its standard streams, its current directory (as it is now) and, but on Windows, its
    /// files. A path is the process's own: the root of the library's files is the file system's.
    /// </summary>
    /// <param name="data">Where the library's data is (<c>Module.Base</c>).</param>
    /// <param name="size">The size of the library's data.</param>
    /// <param name="initialize">The library's <c>_initialize</c>, which <c>crt1-reactor.o</c> has.</param>
    public static unsafe void Start(void* data, long size, delegate*<void*, void> initialize)
    {
        LinuxSyscallHost host;
        lock (s_lock)
        {
            host = LinuxSyscallHost.Default ??= CreateDefault();
        }

        if (!host.TakesHostAddresses)
        {
            throw new InvalidOperationException(
                "LinuxSyscallHost.Default is the host of a program with a memory of its own, and cannot be that of a library whose pointers are addresses of the host: run that program inside LinuxSyscallHost.Run or LinuxSyscallHost.Enter, and leave Default to the libraries.");
        }

        host.Initialize(block => initialize((void*)block));
    }

    private static LinuxSyscallHost CreateDefault()
    {
        var host = new LinuxSyscallHost();
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            host.EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
        }

        // What a path of Linux's is among the drives of Windows is not decided: the library has no files there
        if (!OperatingSystem.IsWindows())
        {
            host.RootDirectory = "/";
            try
            {
                host.CurrentDirectory = Environment.CurrentDirectory;
            }
            catch (IOException)
            {
                // The process's directory was removed: the library is at the root
            }
        }

        return host;
    }
}
