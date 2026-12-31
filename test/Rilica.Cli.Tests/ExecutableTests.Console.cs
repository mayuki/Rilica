using System.Diagnostics;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

public sealed partial class ExecutableTests
{
    /// <summary>
    /// Watches a program in the console that both have: starts it, waits until the console takes escape sequences, tells
    /// it to end (the file <c>go</c>) or sends Ctrl+C, and writes the console's modes, while it ran and after it.
    /// </summary>
    private const string Watcher =
        """
        using System;
        using System.IO;
        using System.Runtime.InteropServices;

        namespace Own;

        public static unsafe class Watcher
        {
            private const uint Usual = 3, Terminal = 4;

            private struct StartupInfo
            {
                public int Size;
                public nint Reserved, Desktop, Title;
                public fixed int Window[8];
                public short Show, Reserved2;
                public nint Reserved3, Input, Output, Error;
            }

            private struct ProcessInformation
            {
                public nint Process, Thread;
                public int ProcessId, ThreadId;
            }

            [DllImport("kernel32", CharSet = CharSet.Unicode)]
            private static extern nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
            [DllImport("kernel32")] private static extern int SetHandleInformation(nint handle, uint mask, uint flags);
            [DllImport("kernel32")] private static extern int GetConsoleMode(nint console, uint* mode);
            [DllImport("kernel32")] private static extern int SetConsoleMode(nint console, uint mode);
            [DllImport("kernel32")] private static extern int SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handler, int add);
            [DllImport("kernel32")] private static extern int GenerateConsoleCtrlEvent(uint kind, uint group);
            [DllImport("kernel32")]
            private static extern int CreateProcessW(nint application, char* command, nint process, nint thread, int inherit, uint flags, nint environment, nint directory, StartupInfo* start, ProcessInformation* information);
            [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
            [DllImport("kernel32")] private static extern int TerminateProcess(nint process, uint code);

            [UnmanagedCallersOnly]
            private static int GoOn(uint kind) => 1;

            private static uint Mode(nint console)
            {
                uint mode;
                return GetConsoleMode(console, &mode) != 0 ? mode : 999;
            }

            public static int Run(string[] arguments, delegate*<void*, void> start)
            {
                const uint ReadAndWrite = 0xc0000000, Shared = 3, Existing = 3;
                nint input = CreateFileW("CONIN$", ReadAndWrite, Shared, 0, Existing, 0, 0), output = CreateFileW("CONOUT$", ReadAndWrite, Shared, 0, Existing, 0, 0);
                SetHandleInformation(input, 1, 1);
                SetHandleInformation(output, 1, 1);
                SetConsoleMode(output, Usual);

                // (whoever runs the tests may ignore Ctrl+C, which is inherited)
                SetConsoleCtrlHandler(null, 0);
                SetConsoleCtrlHandler(&GoOn, 1);

                var info = new StartupInfo { Size = sizeof(StartupInfo), Input = input, Output = output, Error = output };
                const int HasHandles = 0x100;
                info.Window[7] = HasHandles;
                ProcessInformation process;
                fixed (char* command = $"\"{arguments[0]}\" program.dll {arguments[1]}")
                {
                    if (CreateProcessW(0, command, 0, 0, 1, 0, 0, 0, &info, &process) == 0)
                    {
                        return 1;
                    }
                }

                const uint Waits = 258;
                uint state = Waits;
                for (int i = 0; i < 3000 && (Mode(output) & Terminal) == 0 && state == Waits; i++)
                {
                    state = WaitForSingleObject(process.Process, 10);
                }

                uint between = Mode(output);
                if (arguments[1] == "control")
                {
                    GenerateConsoleCtrlEvent(0, 0);
                }
                else
                {
                    File.WriteAllText("go", "");
                }

                state = WaitForSingleObject(process.Process, 30000);
                TerminateProcess(process.Process, 99);
                File.WriteAllText("modes.txt", $"{between} {Mode(output)}{(state == 0 ? "" : " (it did not end)")}");
                return 0;
            }
        }
        """;

    [Theory]
    [InlineData("return")]
    [InlineData("exit")]
    [InlineData("abort")]
    [InlineData("trap")]
    [InlineData("control")]

    // (settings of the terminal change the same mode: they are put back to what was before the sequences)
    [InlineData("settings")]
    public void PutsAConsoleBackThatWasToldToTakeEscapeSequences(string end)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has such consoles.");
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Watcher));
        string[] inputs = Inputs(Library.Musl,
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <termios.h>
            #include <unistd.h>
            int main(int argc, char **argv)
            {
                printf("\033[1mbold\033[0m\n");
                fflush(stdout);
                while (access("go", F_OK)) usleep(10000);
                if (!strcmp(argv[1], "exit")) _exit(3);
                if (!strcmp(argv[1], "abort")) abort();
                if (!strcmp(argv[1], "trap")) __builtin_trap();
                if (!strcmp(argv[1], "settings"))
                {
                    struct termios raw;
                    if (tcgetattr(1, &raw)) return 1;
                    cfmakeraw(&raw);
                    return tcsetattr(1, TCSANOW, &raw);
                }

                return 0;
            }
            """);
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("program.dll"), "--executable"]));
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("watcher.dll"), "--main", "Own.Watcher,Own", "--reference", At("Own.dll")]));

        // (a process that has no window of its own has a console of its own nevertheless)
        var start = new ProcessStartInfo(Dotnet, [At("watcher.dll"), Dotnet, end]) { WorkingDirectory = _directory, UseShellExecute = false, CreateNoWindow = true };
        using var watcher = Process.Start(start)!;
        watcher.WaitForExit();
        Assert.Equal((0, "7 3"), (watcher.ExitCode, File.ReadAllText(At("modes.txt"))));
    }
}
