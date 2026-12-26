// Runs a program that `rilica compile` made of a C program and its C library (wasi-libc): it gives the program a memory
// that can grow and a host of WASI, and calls its start. It is for the benchmark, which has one host for the programs of
// every subject and gives them a directory; a program that is to start by itself is compiled with `--executable`.
//
//   dotnet run --project eng/bench/programs/wasi-run -- [--dir NAME=DIRECTORY]... Program.dll [ARGUMENTS]...
//
// The program is compiled with its imports of WASI bound to the host's type:
//
//   rilica compile program.bc crt1-command.o libc.a --export _start \
//       --import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi \
//       --reference Rilica.Wasi.dll -o Program.dll
using System.Collections;
using System.Reflection;
using Rilica.Runtime;
using Rilica.Wasi;

// The directories the program may use, each under the name the program knows it by
var directories = new List<(string Name, string Directory)>();
int first = 0;
for (; first + 1 < args.Length && args[first] == "--dir"; first += 2)
{
    string[] parts = args[first + 1].Split('=', 2);
    directories.Add(parts.Length == 2 ? (parts[0], parts[1]) : (parts[0], parts[0]));
}

if (first >= args.Length)
{
    Console.Error.WriteLine("usage: WasiRun [--dir NAME=DIRECTORY]... Program.dll [ARGUMENTS]...");
    return 2;
}

var assembly = Assembly.LoadFrom(Path.GetFullPath(args[first]));
var module = assembly.GetTypes().Single(static type => type.Name == "Module");
var exports = assembly.GetTypes().Single(static type => type.Name == "Exports");
var start = exports.GetMethod("_start")?.CreateDelegate<Action>()
    ?? throw new InvalidOperationException("The program exports no _start: link it with crt1-command.o and --export _start.");

// The memory the program asks for to begin with; its allocator asks for more as far as its addresses reach
using var memory = LinearMemory.Allocate((long)module.GetField("MemoryMinimum")!.GetRawConstantValue()!);
memory.Maximum = memory.Capacity;
module.GetMethod("Initialize")!.Invoke(null, [memory]);

using var wasi = new WasiHost(memory);
wasi.Arguments.AddRange(args[first..]);
foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
{
    wasi.EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
}

foreach (var (name, directory) in directories)
{
    wasi.Preopen(name, directory);
}

return wasi.Run(start);
