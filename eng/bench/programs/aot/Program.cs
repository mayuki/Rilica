// Runs a program that `rilica compile --namespace Bench` made, as samples/WasiRun does, with the program a part of
// this executable and not an assembly that is loaded: what a Native AOT executable of a program is.
//
//   run [--dir NAME=DIRECTORY]... [ARGUMENTS]...
using System.Collections;
using Rilica.Runtime;
using Rilica.Wasi;

var directories = new List<(string Name, string Directory)>();
int first = 0;
for (; first + 1 < args.Length && args[first] == "--dir"; first += 2)
{
    string[] parts = args[first + 1].Split('=', 2);
    directories.Add(parts.Length == 2 ? (parts[0], parts[1]) : (parts[0], parts[0]));
}

using var memory = LinearMemory.Allocate(Bench.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;
Bench.Module.Initialize(memory);

using var wasi = new WasiHost(memory);

// (the program's own name comes first among its arguments, as a file's does for WasiRun)
wasi.Arguments.Add("program");
wasi.Arguments.AddRange(args[first..]);
foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
{
    wasi.EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
}

foreach (var (name, directory) in directories)
{
    wasi.Preopen(name, directory);
}

return wasi.Run(Bench.Exports._start);
