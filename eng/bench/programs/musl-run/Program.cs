// Runs a program that `rilica compile` made of a C program for Linux on AArch64 and its C library (musl): it gives the
// program a memory that can grow and a host of system calls, and calls its start. It is for the benchmark, which has one
// host for the programs of every subject and gives them a directory; a program that is to start by itself is compiled
// with `--executable`.
//
//   dotnet run --project eng/bench/programs/musl-run -- [--root DIRECTORY] [--network] Program.dll [ARGUMENTS]...
//
// The program is compiled with its system calls bound to the host's type:
//
//   rilica compile program.bc crt1.o libc.a --export _start_c \
//       --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
//       --reference Rilica.LinuxSyscalls.dll -o Program.dll
//
// Without --root the program has no files, and with `--root /` those that this process has, from where it is.
// --network gives it the network as well.
//
// One compiled with `--address-model host` runs as well. It has no memory of its own to be given: what a wrong pointer
// of the program's reaches is this process.
using System.Collections;
using System.Reflection;
using Rilica.LinuxSyscalls;
using Rilica.Runtime;

// The directory that is the program's /: without one it has no files. And whether it has the network
string? root = null;
bool network = false;
int first = 0;
for (; first < args.Length && args[first].StartsWith("--", StringComparison.Ordinal); first++)
{
    if (args[first] == "--network")
    {
        network = true;
    }
    else if (args[first] == "--root" && first + 1 < args.Length)
    {
        // (on Windows all files are in no directory of the system's)
        root = args[++first] is "/" ? LinuxSyscallHost.FileSystemRoot : args[first];
    }
    else
    {
        first = args.Length;
    }
}

if (first >= args.Length)
{
    Console.Error.WriteLine("usage: MuslRun [--root DIRECTORY] [--network] Program.dll [ARGUMENTS]...");
    return 2;
}

var assembly = Assembly.LoadFrom(Path.GetFullPath(args[first]));
var module = assembly.GetTypes().Single(static type => type.Name == "Module");
var exports = assembly.GetTypes().Single(static type => type.Name == "Exports");
var entry = exports.GetMethod("_start_c")
    ?? throw new InvalidOperationException("The program exports no _start_c: link it with crt1.o and --export _start_c.");

using var memory = module.GetField("MemoryMinimum") is { } minimum ? LinearMemory.Allocate((long)minimum.GetRawConstantValue()!) : null;
Action<long> start;
if (memory is not null)
{
    // The memory is what the program is linked to; what it asks for comes after it, as far as its addresses reach
    memory.Maximum = memory.Capacity;
    module.GetMethod("Initialize")!.Invoke(null, [memory]);
    start = entry.CreateDelegate<Action<long>>();
}
else
{
    // The pointers of the program are addresses of the process, and it initializes itself
    unsafe
    {
        var startAt = entry.CreateDelegate<StartAt>();
        start = block => startAt((void*)block);
    }
}

using var linux = memory is null ? new LinuxSyscallHost() : new LinuxSyscallHost(memory);
linux.RootDirectory = root;
if (root == LinuxSyscallHost.FileSystemRoot)
{
    // With all files that the process has, the program starts where the process is
    linux.CurrentDirectory = Environment.CurrentDirectory;
}

linux.HasNetwork = network;
linux.Arguments.AddRange(args[first..]);
foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
{
    linux.EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
}

return linux.Run(start);

internal unsafe delegate void StartAt(void* block);
