using System.Diagnostics;
using System.Runtime.InteropServices;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// What a console of Windows tells its programs, and a terminal by signals: that somebody has pressed Ctrl+C, or closed it.
public sealed partial class ExecutableTests
{
    /// <summary>
    /// Runs a program in the console that both have, and has the console send what it asks for: Ctrl+C or Ctrl+Break. All that is
    /// written besides goes to a file, with the exit code.
    /// </summary>
    private const string Presser =
        """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Runtime.InteropServices;

        namespace Own;

        public static unsafe class Presser
        {
            [DllImport("kernel32")] private static extern int SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handler, int add);
            [DllImport("kernel32")] private static extern int GenerateConsoleCtrlEvent(uint kind, uint group);

            [UnmanagedCallersOnly]
            private static int GoOn(uint kind) => 1;

            public static int Run(string[] arguments, delegate*<void*, void> start)
            {
                // (whoever runs the tests may ignore Ctrl+C, which is inherited)
                SetConsoleCtrlHandler(null, 0);
                SetConsoleCtrlHandler(&GoOn, 1);
                using var process = Process.Start(new ProcessStartInfo(arguments[0], ["program.dll", arguments[1]]) { RedirectStandardOutput = true })!;
                using var limit = new System.Threading.Timer(_ => process.Kill(), null, 60000, -1);
                string written = "";
                while (process.StandardOutput.ReadLine() is { } line)
                {
                    if (line == "! INT") GenerateConsoleCtrlEvent(0, 0);
                    else if (line == "! QUIT") GenerateConsoleCtrlEvent(1, 0);
                    else written += line + ", ";
                }

                process.WaitForExit();
                File.WriteAllText(arguments[1] + ".txt", $"{written}{process.ExitCode:x}");
                return 0;
            }
        }
        """;

    /// <summary>A console has two keys that are signals on Linux too, by which its programs are told to end or to leave off.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void CallsItsHandlersForTheKeysOfAConsole(string model)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "What a terminal sends elsewhere is a signal as any other.");
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Presser));
        string[] inputs = Inputs(
            Library.Musl,
            AsksForSignals +
            """
            static void both(void)
            {
                set(SIGINT, note, 0);
                set(SIGQUIT, note, 0);
                ask("INT");
                while (!count) nap();
                printf("%d\n", last);
                ask("QUIT");
                while (count < 2) nap();
                printf("%d\n", last);
            }

            static void computes(void)
            {
                set(SIGINT, note, 0);
                ask("INT");
                while (!count) { }
                printf("%d\n", last);
            }

            static void polls(void)
            {
                int ends[2];
                pipe(ends);
                struct pollfd entry = { ends[0], POLLIN };
                sigset_t before = change(SIG_BLOCK, SIGINT);
                set(SIGINT, note, 0);
                ask("INT");
                printf("%d %d", ppoll(&entry, 1, 0, &before), errno == EINTR);
                printf(" %d\n", last);
            }

            static void waits(void)
            {
                int signal;
                sigset_t all;
                sigfillset(&all);
                sigprocmask(SIG_BLOCK, &all, 0);
                ask("INT");
                printf("%d", sigwait(&all, &signal));
                printf(" %d\n", signal);
            }

            static void ignores(void)
            {
                set(SIGINT, SIG_IGN, 0);
                set(SIGQUIT, note, 0);
                ask("INT");
                ask("QUIT");
                while (!count) nap();
                printf("%d %d\n", count, last);
            }

            static void once(void)
            {
                set(SIGINT, note, SA_RESETHAND);
                ask("INT");
                while (!count) nap();
                printf("%d\n", count);
                ask("INT");
                for (int i = 0; i < 100; i++) nap();
                puts("lives");
            }

            static void others(void)
            {
                set(SIGQUIT, note, 0);
                ask("INT");
                for (int i = 0; i < 100; i++) nap();
                puts("lives");
            }

            int main(int argc, char **argv)
            {
                static const struct { const char *name; void (*run)(void); } ways[] = {
                    { "both", both }, { "computes", computes }, { "polls", polls }, { "waits", waits }, { "ignores", ignores }, { "once", once }, { "others", others }
                };
                for (int i = 0; i < sizeof ways / sizeof *ways; i++)
                {
                    if (!strcmp(argv[1], ways[i].name)) ways[i].run();
                }

                return 0;
            }
            """);
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("program.dll"), "--executable", "--address-model", model]));
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("presser.dll"), "--main", "Own.Presser,Own", "--reference", At("Own.dll")]));

        // (c000013a is what a process ends with that does nothing about these keys)
        CheckWays(
            """
            both: 2, 3, 0
            computes: 2, 0
            polls: -1 1 2, 0
            waits: 0 2, 0
            ignores: 1 3, 0
            once: 1, c000013a
            others: c000013a
            """,
            way =>
            {
                // (a process that has no window of its own has a console of its own nevertheless)
                // (and it was compiled against the .NET that runs this test, which needs not be the one that a program gets by itself)
                string version = Path.GetFileName(Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()));
                var start = new ProcessStartInfo(Dotnet, ["--fx-version", version, At("presser.dll"), Dotnet, way]) { WorkingDirectory = _directory, UseShellExecute = false, CreateNoWindow = true };
                using var presser = Process.Start(start)!;
                presser.WaitForExit();
                return File.ReadAllText(At(way + ".txt"));
            });
    }

    /// <summary>Starts a program in a console of its own, closes that once the program is ready, and writes what it has ended with.</summary>
    private const string Closer =
        """
        using System;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Threading;

        namespace Own;

        public static unsafe class Closer
        {
            private struct StartupInfo
            {
                public int Size;
                public nint Reserved, Desktop, Title;
                public fixed int Window[8];
                public short Show, Reserved2;
                public nint Reserved3, Input, Output, Error, Attributes;
            }

            private struct ProcessInformation
            {
                public nint Process, Thread;
                public int ProcessId, ThreadId;
            }

            [DllImport("kernel32")] private static extern int CreatePipe(nint* read, nint* write, nint security, uint size);
            [DllImport("kernel32")] private static extern int ReadFile(nint file, byte* buffer, int size, int* read, nint overlapped);
            [DllImport("kernel32")] private static extern int CreatePseudoConsole(uint size, nint input, nint output, uint flags, nint* console);
            [DllImport("kernel32")] private static extern void ClosePseudoConsole(nint console);
            [DllImport("kernel32")] private static extern int InitializeProcThreadAttributeList(byte* list, int count, uint flags, nuint* size);
            [DllImport("kernel32")] private static extern int UpdateProcThreadAttribute(byte* list, uint flags, nuint attribute, nint value, nuint size, nint before, nint sizeBefore);
            [DllImport("kernel32")]
            private static extern int CreateProcessW(nint application, char* command, nint process, nint thread, int inherit, uint flags, nint environment, nint directory, StartupInfo* start, ProcessInformation* information);
            [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
            [DllImport("kernel32")] private static extern int GetExitCodeProcess(nint process, uint* code);
            [DllImport("kernel32")] private static extern int TerminateProcess(nint process, uint code);

            public static int Run(string[] arguments, delegate*<void*, void> start)
            {
                const uint Size = 80 | 25 << 16;
                nint input, typing, showing, output, console;
                CreatePipe(&input, &typing, 0, 0);
                CreatePipe(&showing, &output, 0, 0);
                if (CreatePseudoConsole(Size, input, output, 0, &console) != 0)
                {
                    return 1;
                }

                // (the console waits for whoever shows what it writes)
                nint shown = showing;
                new Thread(() =>
                {
                    byte* buffer = stackalloc byte[4096];
                    int read;
                    while (ReadFile(shown, buffer, 4096, &read, 0) != 0) { }
                }) { IsBackground = true }.Start();

                const nuint OfConsole = 0x20016;
                byte* attributes = stackalloc byte[1024];
                nuint size = 1024;
                InitializeProcThreadAttributeList(attributes, 1, 0, &size);
                UpdateProcThreadAttribute(attributes, 0, OfConsole, console, (nuint)sizeof(nint), 0, 0);

                // (without handles of its own it would have those of this process, which are of no console)
                const int HasHandles = 0x100;
                const uint HasAttributes = 0x80000;
                var info = new StartupInfo { Size = sizeof(StartupInfo), Attributes = (nint)attributes };
                info.Window[7] = HasHandles;
                ProcessInformation process;
                fixed (char* command = $"\"{arguments[0]}\" program.dll")
                {
                    if (CreateProcessW(0, command, 0, 0, 0, HasAttributes, 0, 0, &info, &process) == 0)
                    {
                        return 2;
                    }
                }

                const uint Waits = 258;
                while (!File.Exists("ready") && WaitForSingleObject(process.Process, 10) == Waits) { }
                ClosePseudoConsole(console);
                uint state = WaitForSingleObject(process.Process, 30000), code;
                TerminateProcess(process.Process, 99);
                GetExitCodeProcess(process.Process, &code);
                File.WriteAllText("code.txt", state == 0 ? $"{code:x}" : "it did not end");
                return 0;
            }
        }
        """;

    /// <summary>The system would end the program as soon as it knows of that, and leaves it a few seconds here.</summary>
    [Fact]
    public void ComesToItsEndWhereItsConsoleIsClosed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "What a terminal sends elsewhere is a signal as any other.");
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Closer));
        string[] inputs = Inputs(
            Library.Musl,
            AsksForSignals +
            """
            static void say(const char *name, const char *what)
            {
                FILE *file = fopen(name, "w");
                fputs(what, file);
                fclose(file);
            }

            int main(void)
            {
                set(SIGHUP, note, 0);
                say("ready", "");
                while (!count) nap();
                for (int i = 0; i < 5; i++) nap();
                say("last.txt", last == SIGHUP ? "in order" : "another signal");
                return 3;
            }
            """);
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("program.dll"), "--executable"]));
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("closer.dll"), "--main", "Own.Closer,Own", "--reference", At("Own.dll")]));

        using var closer = Process.Start(new ProcessStartInfo(Dotnet, [At("closer.dll"), Dotnet]) { WorkingDirectory = _directory })!;
        closer.WaitForExit();
        Assert.Equal((0, "3", "in order"), (closer.ExitCode, File.ReadAllText(At("code.txt")), File.ReadAllText(At("last.txt"))));
    }
}
