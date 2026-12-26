// Runs a program that `rilica compile --address-model host --namespace Bench` made of a C program for Linux on AArch64
// and musl, as samples/MuslRun does, with the program a part of this executable and not an assembly that is loaded:
// what a Native AOT executable of a program is.
//
//   run [--root DIRECTORY] [ARGUMENTS]...
using System.Collections;
using Rilica.LinuxSyscalls;

string? root = null;
int first = 0;
if (args.Length > 1 && args[0] == "--root")
{
    root = args[1];
    first = 2;
}

using var linux = new LinuxSyscallHost();
linux.RootDirectory = root;

// (the program's own name comes first among its arguments, as a file's does for MuslRun)
linux.Arguments.Add("program");
linux.Arguments.AddRange(args[first..]);
foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
{
    linux.EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
}

return linux.Run(static block =>
{
    unsafe
    {
        Bench.Exports._start_c((void*)block);
    }
});
