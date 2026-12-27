using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// Another program in the place of this one (execve). Its descriptors, its directory and its signals are to be set before
// the system is asked for it, and nothing of that may be left where it answers with an error: while the numbers are the
// other program's, every thread of .NET's that writes to what it knows by one would write to a file of the program's.
internal static unsafe partial class HostKernel
{
    public sealed partial class NewProgram
    {
        /// <summary>
        /// Puts the program in the place of this one: the process stays, with its number, and all else of it is gone. Only an
        /// error comes back, after which everything is as it was.
        /// </summary>
        /// <param name="path">The program, by a path from the directory that it begins in, or null for <paramref name="descriptor"/>.</param>
        /// <param name="descriptor">What the program was opened by, on Linux.</param>
        /// <param name="arguments">Its arguments, the last of which is null.</param>
        /// <param name="variables">Its environment variables, in the same way.</param>
        public long Replace(byte* path, int descriptor, byte** arguments, byte** variables)
        {
            if (s_isMacOS)
            {
                return path is null ? -(long)LinuxErrno.NotImplemented : ReplaceOnMacOS(path, arguments, variables);
            }

            long result = 0;
            var thread = new Thread(() => result = ReplaceOnThread(path, descriptor, arguments, variables));
            thread.Start();
            thread.Join();
            return result;
        }

        /// <summary>
        /// The system does all of it in one call, but its errors may come after it has moved the descriptors. So the program is
        /// started beside this one first, where it is ended before it does anything: what fails, fails there.
        /// </summary>
        private long ReplaceOnMacOS(byte* path, byte** arguments, byte** variables)
        {
            const int InPlace = 0x40, Suspended = 0x80;
            const int Kill = 9;
            long process = Start(path, arguments, variables, Suspended);
            if (process < 0)
            {
                return process;
            }

            _ = kill((int)process, Kill);
            _ = Wait((int)process, 0, out _, null);
            RemoveFilesOfRuntime();
            long error = Start(path, arguments, variables, InPlace);
            throw new InvalidOperationException($"The system started a program and did not put it in the place of this one ({(LinuxErrno)(-error)}).");
        }

        /// <summary>
        /// Linux does one thing after the other. It can give a thread a list of descriptors and a directory of its own, which
        /// is what this one, that nothing else runs on, does first: so no other thread sees any of it.
        /// </summary>
        private long ReplaceOnThread(byte* path, int descriptor, byte** arguments, byte** variables)
        {
            const int OfFiles = 0x400, OfDirectory = 0x200;
            const int CloseRange = 436, Unshares = 2;
            string? before = null;
            if (unshare(OfFiles | OfDirectory) != 0)
            {
                // (Docker forbids that call. This one does so for descriptors alone, and closes none if it begins behind them all.)
                if (syscall(CloseRange, uint.MaxValue, uint.MaxValue, Unshares) != 0)
                {
                    return -(long)LinuxErrno.NotPermitted;
                }

                before = _directory is null ? null : Environment.CurrentDirectory;
            }

            if (_directory is not null && chdir(_directory) != 0)
            {
                return Answer(-1);
            }

            var calls = new Calls(NativeLibrary.GetMainProgramHandle());
            int behind = 1 + _given.Select(static one => one.Number).Concat(_closed).DefaultIfEmpty(0).Max();
            Place[] places = [.. _given.Select(one => PlaceOf(one.Number, one.Descriptor, behind)), .. _closed.Select(number => PlaceOf(number, -1, behind))];
            fixed (Place* first = places)
            {
                // Everything that .NET still has to do for a method before it runs is to be done while the numbers are its own
                byte nothing = 0;
                Place none = new() { Number = -1, Source = int.MaxValue, Before = -1 };
                byte* list = null;
                _ = Execute(&calls, &none, 1, 0, resetsPipe: false, &nothing, -1, &list, &list);
                _ = Execute(&calls, null, 0, 0, resetsPipe: false, &nothing, -1, &list, &list);

                const int Pipe = 13, IsProgram = 1;
                if (path is null || access(path, IsProgram) == 0)
                {
                    RemoveFilesOfRuntime();
                }

                int error = Execute(&calls, first, places.Length, _mask, (_defaults >> (Pipe - 1) & 1) != 0, path, descriptor, arguments, variables);
                if (before is not null)
                {
                    _ = chdir(before);
                }

                return -(long)(ErrnoOf(error) ?? LinuxErrno.IO);
            }
        }

        /// <summary>
        /// Removes what debuggers and tools for diagnosis find this process by, which .NET itself does when it ends. (Where the
        /// other program does not begin after all, they do not find it any more.)
        /// </summary>
        private static void RemoveFilesOfRuntime()
        {
            // By the process's number and, as another container may have that and the same directory, the time that it began at
            const int StartTime = 19;
            string process = $"{Environment.ProcessId}-" + (s_isMacOS ? "*" : File.ReadAllText("/proc/self/stat").Split(") ")[^1].Split(' ')[StartTime]);
            string directory = Path.GetTempPath();
            foreach (string name in (ReadOnlySpan<string>)[$"dotnet-diagnostic-{process}-socket", $"clr-debug-pipe-{process}-in", $"clr-debug-pipe-{process}-out"])
            {
                try
                {
                    foreach (string file in s_isMacOS ? Directory.GetFiles(directory, name) : [Path.Combine(directory, name)])
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // It is left there, as by a process that was killed
                }
            }
        }

        /// <summary>One of the numbers that the other program is to have something else at, or nothing.</summary>
        private struct Place
        {
            /// <summary>The number, what it is to be of (or -1), what it was of (or -1), and whether that is closed for another program.</summary>
            public int Number, Source, Before, Flags;
        }

        private static Place PlaceOf(int number, int source, int behind)
        {
            const int CloseOnExecute = 0x80000;
            using var now = new Microsoft.Win32.SafeHandles.SafeFileHandle(number, ownsHandle: false);
            bool isInherited = IsInherited(number);

            // (whoever began to close it here would close it for this thread alone, which ends right after)
            return new()
            {
                Number = number,
                Source = source,
                Before = DuplicateFrom(now, behind, out var kept) < 0 ? -1 : Release(kept),
                Flags = isInherited ? 0 : CloseOnExecute,
            };
        }

        private static int Release(SafeHandle handle)
        {
            int number = (int)handle.DangerousGetHandle();
            handle.SetHandleAsInvalid();
            return number;
        }

        /// <summary>
        /// The C library's functions that <see cref="Execute"/> calls, by their addresses: a call of one that is declared is
        /// looked up when it is made first, and may be compiled anew at any later one.
        /// </summary>
        private readonly struct Calls(nint library)
        {
            public readonly delegate* unmanaged<int, int, int, int> Move = (delegate* unmanaged<int, int, int, int>)NativeLibrary.GetExport(library, "dup3");
            public readonly delegate* unmanaged<int, int> Close = (delegate* unmanaged<int, int>)NativeLibrary.GetExport(library, "close");
            public readonly delegate* unmanaged<int, void*, void*, int> SetAction = (delegate* unmanaged<int, void*, void*, int>)NativeLibrary.GetExport(library, "sigaction");
            public readonly delegate* unmanaged<int, void*, void*, int> SetMask = (delegate* unmanaged<int, void*, void*, int>)NativeLibrary.GetExport(library, "sigprocmask");
            public readonly delegate* unmanaged<byte*, byte**, byte**, int> Execute = (delegate* unmanaged<byte*, byte**, byte**, int>)NativeLibrary.GetExport(library, "execve");
            public readonly delegate* unmanaged<int, byte**, byte**, int> ExecuteOpened = (delegate* unmanaged<int, byte**, byte**, int>)NativeLibrary.GetExport(library, "fexecve");
            public readonly delegate* unmanaged<int*> Error = (delegate* unmanaged<int*>)NativeLibrary.GetExport(library, "__errno_location");
        }

        /// <summary>
        /// Moves the descriptors to their numbers and calls <c>execve</c>, or puts them back and answers its error.
        /// </summary>
        /// <remarks>
        /// .NET's own descriptors are lost to this thread meanwhile, that of the memory for compiled code among them, and so
        /// nothing may be compiled, looked up or allocated here. The method is compiled once and for all, therefore, and calls
        /// nothing but addresses that it is given. The signals are held back, since .NET's handler writes to a pipe.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
        private static int Execute(
            Calls* calls, Place* places, int count, ulong mask, bool resetsPipe, byte* path, int descriptor, byte** arguments, byte** variables)
        {
            const int Pipe = 13, Sets = 2;

            // (sigset_t has 128 bytes at most, and struct sigaction less than 256, which begins with the handler)
            const int WordsOfSet = 16, WordsOfAction = 32;
            ulong* all = stackalloc ulong[WordsOfSet], before = stackalloc ulong[WordsOfSet], signals = stackalloc ulong[WordsOfSet];
            ulong* action = stackalloc ulong[WordsOfAction], actionBefore = stackalloc ulong[WordsOfAction];
            for (int i = 0; i < WordsOfSet; i++)
            {
                (all[i], signals[i]) = (ulong.MaxValue, 0);
            }

            for (int i = 0; i < WordsOfAction; i++)
            {
                action[i] = 0;
            }

            *signals = mask;
            int error = 0;
            calls->SetMask(Sets, all, before);
            for (int i = 0; i < count; i++)
            {
                if (places[i].Source < 0)
                {
                    calls->Close(places[i].Number);
                }
                else if (calls->Move(places[i].Source, places[i].Number, 0) < 0)
                {
                    error = *calls->Error();
                }
            }

            if (error == 0)
            {
                // (.NET has the process ignore this one, which the other program would go on with. No thread has a mask or an
                // action of its own for it: for this moment one that writes to a closed pipe would end the process.)
                if (resetsPipe)
                {
                    calls->SetAction(Pipe, action, actionBefore);
                }

                calls->SetMask(Sets, signals, null);
                if (path is null)
                {
                    calls->ExecuteOpened(descriptor, arguments, variables);
                }
                else
                {
                    calls->Execute(path, arguments, variables);
                }

                error = *calls->Error();
                calls->SetMask(Sets, all, null);
                if (resetsPipe)
                {
                    calls->SetAction(Pipe, actionBefore, null);
                }
            }

            for (int i = count; --i >= 0;)
            {
                if (places[i].Before < 0)
                {
                    calls->Close(places[i].Number);
                }
                else
                {
                    calls->Move(places[i].Before, places[i].Number, places[i].Flags);
                }
            }

            calls->SetMask(Sets, before, null);
            return error;
        }
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial int unshare(int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial long syscall(long number, uint first, uint last, int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int chdir(string directory);

    [LibraryImport("libc")]
    private static partial int access(byte* path, int mode);
#pragma warning restore IDE1006
}
