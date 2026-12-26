namespace Rilica.Wasi;

/// <summary>
/// The functions of the module <c>wasi_snapshot_preview1</c>, as the static methods a compiled program calls for its
/// imports of that module (<c>rilica compile --import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi</c>).
/// Each is named as the import and has its signature, for a program of 32-bit pointers; each is answered by the
/// thread's <see cref="WasiHost"/>.
/// </summary>
#pragma warning disable IDE1006 // The names are the imports'
public static class WasiSnapshotPreview1
{
    /// <summary>
    /// Calls the host, and makes an error of the host's own work (a file that is not there, a pointer outside the
    /// memory) the number the program expects. The arguments go in a tuple so that nothing is allocated for a call.
    /// </summary>
    private static int Call<T>(T arguments, Func<WasiHost, T, WasiErrno> function)
    {
        var host = WasiHost.Current;
        try
        {
            return (int)function(host, arguments);
        }
        catch (Exception e) when (WasiHost.ErrnoOf(e) is { } errno)
        {
            // (128 and the number of SIGPIPE, which is what a shell has of a process that it ended)
            return errno == WasiErrno.BrokenPipe && host.EndsWithItsPipe ? throw new WasiExitException(128 + 13) : (int)errno;
        }
    }

    public static int args_get(int pointers, int buffer) =>
        Call((pointers, buffer), static (host, a) => host.ArgsGet(a.pointers, a.buffer));

    public static int args_sizes_get(int count, int size) =>
        Call((count, size), static (host, a) => host.ArgsSizesGet(a.count, a.size));

    public static int environ_get(int pointers, int buffer) =>
        Call((pointers, buffer), static (host, a) => host.EnvironGet(a.pointers, a.buffer));

    public static int environ_sizes_get(int count, int size) =>
        Call((count, size), static (host, a) => host.EnvironSizesGet(a.count, a.size));

    public static int clock_res_get(int clock, int resolution) =>
        Call((clock, resolution), static (host, a) => host.ClockResGet(a.clock, a.resolution));

    public static int clock_time_get(int clock, long precision, int time) =>
        Call((clock, time), static (host, a) => host.ClockTimeGet(a.clock, a.time));

    public static int fd_advise(int descriptor, long offset, long length, int advice) =>
        Call(descriptor, static (host, descriptor) => host.FdAdvise(descriptor));

    public static int fd_allocate(int descriptor, long offset, long length) =>
        Call((descriptor, offset, length), static (host, a) => host.FdAllocate(a.descriptor, a.offset, a.length));

    public static int fd_close(int descriptor) =>
        Call(descriptor, static (host, descriptor) => host.FdClose(descriptor));

    public static int fd_datasync(int descriptor) =>
        Call(descriptor, static (host, descriptor) => host.FdSync(descriptor));

    public static int fd_fdstat_get(int descriptor, int buffer) =>
        Call((descriptor, buffer), static (host, a) => host.FdFdstatGet(a.descriptor, a.buffer));

    public static int fd_fdstat_set_flags(int descriptor, int flags) =>
        Call((descriptor, flags), static (host, a) => host.FdFdstatSetFlags(a.descriptor, a.flags));

    public static int fd_fdstat_set_rights(int descriptor, long rights, long inheriting) =>
        Call(descriptor, static (host, descriptor) => host.FdFdstatSetRights(descriptor));

    public static int fd_filestat_get(int descriptor, int buffer) =>
        Call((descriptor, buffer), static (host, a) => host.FdFilestatGet(a.descriptor, a.buffer));

    public static int fd_filestat_set_size(int descriptor, long size) =>
        Call((descriptor, size), static (host, a) => host.FdFilestatSetSize(a.descriptor, a.size));

    public static int fd_filestat_set_times(int descriptor, long accessed, long modified, int flags) =>
        Call((descriptor, accessed, modified, flags), static (host, a) => host.FdFilestatSetTimes(a.descriptor, a.accessed, a.modified, a.flags));

    public static int fd_pread(int descriptor, int vectors, int count, long offset, int read) =>
        Call((descriptor, vectors, count, offset, read), static (host, a) => host.FdPread(a.descriptor, a.vectors, a.count, a.offset, a.read));

    public static int fd_prestat_get(int descriptor, int buffer) =>
        Call((descriptor, buffer), static (host, a) => host.FdPrestatGet(a.descriptor, a.buffer));

    public static int fd_prestat_dir_name(int descriptor, int path, int pathLength) =>
        Call((descriptor, path, pathLength), static (host, a) => host.FdPrestatDirName(a.descriptor, a.path, a.pathLength));

    public static int fd_pwrite(int descriptor, int vectors, int count, long offset, int written) =>
        Call((descriptor, vectors, count, offset, written), static (host, a) => host.FdPwrite(a.descriptor, a.vectors, a.count, a.offset, a.written));

    public static int fd_read(int descriptor, int vectors, int count, int read) =>
        Call((descriptor, vectors, count, read), static (host, a) => host.FdRead(a.descriptor, a.vectors, a.count, a.read));

    public static int fd_readdir(int descriptor, int buffer, int bufferLength, long cookie, int used) =>
        Call((descriptor, buffer, bufferLength, cookie, used), static (host, a) => host.FdReaddir(a.descriptor, a.buffer, a.bufferLength, a.cookie, a.used));

    public static int fd_renumber(int from, int to) =>
        Call((from, to), static (host, a) => host.FdRenumber(a.from, a.to));

    public static int fd_seek(int descriptor, long offset, int whence, int position) =>
        Call((descriptor, offset, whence, position), static (host, a) => host.FdSeek(a.descriptor, a.offset, a.whence, a.position));

    public static int fd_sync(int descriptor) =>
        Call(descriptor, static (host, descriptor) => host.FdSync(descriptor));

    public static int fd_tell(int descriptor, int position) =>
        Call((descriptor, position), static (host, a) => host.FdTell(a.descriptor, a.position));

    public static int fd_write(int descriptor, int vectors, int count, int written) =>
        Call((descriptor, vectors, count, written), static (host, a) => host.FdWrite(a.descriptor, a.vectors, a.count, a.written));

    public static int path_create_directory(int directory, int path, int pathLength) =>
        Call((directory, path, pathLength), static (host, a) => host.PathCreateDirectory(a.directory, a.path, a.pathLength));

    public static int path_filestat_get(int directory, int flags, int path, int pathLength, int buffer) =>
        Call((directory, path, pathLength, buffer), static (host, a) => host.PathFilestatGet(a.directory, a.path, a.pathLength, a.buffer));

    public static int path_filestat_set_times(int directory, int flags, int path, int pathLength, long accessed, long modified, int timeFlags) =>
        Call(
            (directory, path, pathLength, accessed, modified, timeFlags),
            static (host, a) => host.PathFilestatSetTimes(a.directory, a.path, a.pathLength, a.accessed, a.modified, a.timeFlags));

    /// <summary>A second name of a file is not made.</summary>
    public static int path_link(int directory, int flags, int path, int pathLength, int newDirectory, int newPath, int newPathLength) =>
        (int)WasiErrno.NotSupported;

    public static int path_open(int directory, int lookupFlags, int path, int pathLength, int openFlags, long rights, long inheriting, int descriptorFlags, int opened) =>
        Call(
            (directory, path, pathLength, openFlags, rights, descriptorFlags, opened),
            static (host, a) => host.PathOpen(a.directory, a.path, a.pathLength, a.openFlags, a.rights, a.descriptorFlags, a.opened));

    public static int path_readlink(int directory, int path, int pathLength, int buffer, int bufferLength, int used) =>
        Call(
            (directory, path, pathLength, buffer, bufferLength, used),
            static (host, a) => host.PathReadlink(a.directory, a.path, a.pathLength, a.buffer, a.bufferLength, a.used));

    public static int path_remove_directory(int directory, int path, int pathLength) =>
        Call((directory, path, pathLength), static (host, a) => host.PathRemoveDirectory(a.directory, a.path, a.pathLength));

    public static int path_rename(int directory, int path, int pathLength, int newDirectory, int newPath, int newPathLength) =>
        Call(
            (directory, path, pathLength, newDirectory, newPath, newPathLength),
            static (host, a) => host.PathRename(a.directory, a.path, a.pathLength, a.newDirectory, a.newPath, a.newPathLength));

    /// <summary>A link is not made: it could lead out of the directory the host opened.</summary>
    public static int path_symlink(int target, int targetLength, int directory, int path, int pathLength) =>
        (int)WasiErrno.NotSupported;

    public static int path_unlink_file(int directory, int path, int pathLength) =>
        Call((directory, path, pathLength), static (host, a) => host.PathUnlinkFile(a.directory, a.path, a.pathLength));

    public static int poll_oneoff(int subscriptions, int events, int count, int stored) =>
        Call((subscriptions, events, count, stored), static (host, a) => host.PollOneoff(a.subscriptions, a.events, a.count, a.stored));

    /// <summary>Ends the program: nothing of it runs after this, and <see cref="WasiHost.Run"/> returns the code.</summary>
    public static void proc_exit(int code) => throw new WasiExitException(code);

    /// <summary>There are no signals.</summary>
    public static int proc_raise(int signal) => (int)WasiErrno.NotSupported;

    public static int random_get(int buffer, int length) =>
        Call((buffer, length), static (host, a) => host.RandomGet(a.buffer, a.length));

    public static int sched_yield()
    {
        Thread.Yield();
        return (int)WasiErrno.Success;
    }

    // There is no network

    public static int sock_accept(int descriptor, int flags, int accepted) => (int)WasiErrno.NotSupported;

    public static int sock_recv(int descriptor, int vectors, int count, int flags, int received, int receivedFlags) => (int)WasiErrno.NotSupported;

    public static int sock_send(int descriptor, int vectors, int count, int flags, int sent) => (int)WasiErrno.NotSupported;

    public static int sock_shutdown(int descriptor, int how) => (int)WasiErrno.NotSupported;
}
