using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
        /// <param name="descriptor">What the program was opened by, on Linux: a number that the other program has it at.</param>
        /// <param name="isOfThisProcess">Whether that is this process's own number for it, and the other program has none.</param>
        /// <param name="arguments">Its arguments, the last of which is null.</param>
        /// <param name="variables">Its environment variables, in the same way.</param>
        public long Replace(byte* path, int descriptor, bool isOfThisProcess, byte** arguments, byte** variables)
        {
            // (one after the other: where two change the directory of the process, each puts back what it found)
            lock (Starting)
            {
                if (s_isMacOS)
                {
                    return path is null ? -(long)LinuxErrno.NotImplemented : ReplaceOnMacOS(path, arguments, variables);
                }

                long result = 0;
                var thread = new Thread(() => result = ReplaceOnThread(path, descriptor, isOfThisProcess, arguments, variables));
                thread.Start();
                thread.Join();
                return result;
            }
        }

        /// <summary>
        /// The system does all of it in one call, but its errors may come after it has moved the descriptors. So the program is
        /// started beside this one first, where it is ended before it does anything: what fails, fails there.
        /// </summary>
        private long ReplaceOnMacOS(byte* path, byte** arguments, byte** variables)
        {
            const int InPlace = 0x40, Suspended = 0x80;
            const int Kill = 9;

            // In the place of this one, a program is given nothing of a descriptor that is closed for it. So none is, and those
            // are closed after the program has been given what they are of.
            int[] opened = [.. _given.Select(static one => one.Descriptor).Distinct().Where(static number => !IsInherited(number))];
            int[] closed = [.. opened.Except(_given.Select(static one => one.Number))];
            CloseOnStart(opened, false);
            long process = Start(path, arguments, variables, Suspended, closed);
            if (process < 0)
            {
                CloseOnStart(opened, true);
                return process;
            }

            _ = kill((int)process, Kill);
            _ = Wait((int)process, 0, out _, null);
            RemoveFilesOfRuntime();
            long error = Start(path, arguments, variables, InPlace, closed);
            throw new InvalidOperationException($"The system started a program and did not put it in the place of this one ({(LinuxErrno)(-error)}).");
        }

        private static void CloseOnStart(int[] descriptors, bool closes)
        {
            foreach (int descriptor in descriptors)
            {
                using var handle = new SafeFileHandle(descriptor, ownsHandle: false);
                HostKernel.CloseOnStart(handle, closes);
            }
        }

        /// <summary>
        /// Linux does one thing after the other. It can give a thread a list of descriptors and a directory of its own, which
        /// is what this one, that nothing else runs on, does first: so no other thread sees any of it.
        /// </summary>
        private long ReplaceOnThread(byte* path, int descriptor, bool isOfThisProcess, byte** arguments, byte** variables)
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
            Place[] places = [.. _given.Select(one => PlaceOf(one.Number, one.Descriptor, behind)), .. _closed.Select(number => PlaceOf(number, null, behind))];
            if (isOfThisProcess)
            {
                descriptor = DuplicateHere(descriptor, behind);
            }

            if ((isOfThisProcess && descriptor < 0) || places.Any(static place => place.Source < Place.Nothing))
            {
                return -(long)LinuxErrno.TooManyOpenFiles;
            }

            fixed (Place* first = places)
            {
                // Everything that .NET still has to do for a method before it runs, and for each kind of call in it before that is
                // made, is to be done while the numbers are its own: so it runs all that it will, with nothing that there is
                const int Pipe = 13, IsProgram = 1;
                bool resetsPipe = (_defaults >> (Pipe - 1) & 1) != 0;
                byte nothing = 0;
                Place none = new() { Number = -1, Source = int.MaxValue, Before = Place.Nothing };
                byte* list = null;
                _ = Execute(&calls, &none, 1, 0, resetsPipe, isTrial: true, &nothing, -1, &list, &list);
                _ = Execute(&calls, null, 0, 0, resetsPipe, isTrial: true, path is null ? null : &nothing, -1, &list, &list);

                if (path is null || access(path, IsProgram) == 0)
                {
                    RemoveFilesOfRuntime();
                }

                int error = Execute(&calls, first, places.Length, _mask, resetsPipe, isTrial: false, path, descriptor, arguments, variables);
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
            public const int Nothing = -1, Failed = -2;

            /// <summary>The number, what it is to be of (or nothing), what it was of (or nothing), and whether that is closed for another program.</summary>
            public int Number, Source, Before, Flags;
        }

        private static Place PlaceOf(int number, int? source, int behind)
        {
            const int CloseOnExecute = 0x80000;
            return new()
            {
                Number = number,
                Source = source is not { } descriptor ? Place.Nothing : DuplicateHere(descriptor, behind) is >= 0 and var made ? made : Place.Failed,
                Before = Math.Max(DuplicateHere(number, behind), Place.Nothing),
                Flags = IsInherited(number) ? 0 : CloseOnExecute,
            };
        }

        /// <summary>
        /// One more descriptor of what one is of, behind the numbers of the other program, or less than 0. Only this thread has it,
        /// so nobody closes it: it is gone with the thread's list, and by that the process loses no lock on the file, as it would if
        /// it had it and closed it.
        /// </summary>
        private static int DuplicateHere(int descriptor, int behind)
        {
            const int DuplicateCloseOnExecute = 1030;
            using var handle = new SafeFileHandle(descriptor, ownsHandle: false);
            return fcntl(handle, DuplicateCloseOnExecute, behind);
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

            /// <summary>A handler of a signal that does nothing: it looks at its argument alone.</summary>
            public readonly nint Nothing = NativeLibrary.GetExport(library, "abs");
        }

        /// <summary>
        /// Moves the descriptors to their numbers and calls <c>execve</c>, or puts them back and answers its error.
        /// </summary>
        /// <remarks>
        /// .NET's own descriptors are lost to this thread meanwhile, that of the memory for compiled code among them, and so
        /// nothing may be compiled, looked up or allocated here. The method is compiled once and for all, therefore, and calls
        /// nothing but addresses that it is given.
        /// The signals are held back, since .NET's handlers write to a pipe by a number that is the other program's now. They
        /// are let through before <c>execve</c>, as the other program would not take them otherwise, and so without handlers:
        /// a signal does then what it does a moment later in any case.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
        private static int Execute(
            Calls* calls, Place* places, int count, ulong mask, bool resetsPipe, bool isTrial,
            byte* path, int descriptor, byte** arguments, byte** variables)
        {
            const int Pipe = 13, Sets = 2, Signals = 32;

            // (faults and abort, which the runtime needs in its other threads and whose handlers write to none)
            const uint Faults = 1u << 4 | 1u << 5 | 1u << 6 | 1u << 7 | 1u << 8 | 1u << 11;

            // (sigset_t has 128 bytes at most, and struct sigaction less than 256, which begins with the handler)
            const int WordsOfSet = 16, WordsOfAction = 32;
            ulong* all = stackalloc ulong[WordsOfSet], before = stackalloc ulong[WordsOfSet], signals = stackalloc ulong[WordsOfSet];
            ulong* newAction = stackalloc ulong[WordsOfAction], actions = stackalloc ulong[Signals * WordsOfAction];
            uint reset = 0;
            for (int i = 0; i < WordsOfSet; i++)
            {
                (all[i], signals[i]) = (ulong.MaxValue, 0);
            }

            for (int i = 0; i < WordsOfAction; i++)
            {
                newAction[i] = 0;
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
                // (.NET has the process ignore that of a pipe, which the other program would go on with. No thread has an action
                // of its own for a signal, and others may write to a closed pipe just now: so there is a handler that does
                // nothing, which execve takes away. One that a thread is woken by has it already.)
                const ulong Ignores = 1;
                for (int signal = 1; signal < Signals; signal++)
                {
                    ulong* now = actions + (signal * WordsOfAction);
                    if ((Faults >> signal & 1) == 0 && calls->SetAction(signal, null, now) == 0
                        && ((*now > Ignores && *now != (ulong)calls->Nothing) || (signal == Pipe && resetsPipe)))
                    {
                        // (a trial makes the same calls and changes nothing: what comes meanwhile is to find its handler)
                        *newAction = signal == Pipe ? (ulong)calls->Nothing : 0;
                        calls->SetAction(signal, isTrial ? now : newAction, null);
                        reset |= 1u << signal;
                    }
                }

                calls->SetMask(Sets, isTrial ? all : signals, null);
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
                for (int signal = 1; signal < Signals; signal++)
                {
                    if ((reset >> signal & 1) != 0)
                    {
                        calls->SetAction(signal, actions + (signal * WordsOfAction), null);
                    }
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
