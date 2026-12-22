using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Rilica.Runtime;
using Rilica.Samples.KernelBoot;

// Boots a kernel that Rilica compiled, as far as a host with a console, a clock and tasks takes it.
//
//   KernelBoot KERNEL.dll [--memory MiB] [--cmdline "..."] [--initrd FILE] [--seconds N]
//
// The kernel's imports are bound here by name to static methods: the WASI functions it uses (WasiImports), the task
// switch (TaskSwitcher), the drivers' "init" calls, which answer that there is no such device, and the CPU contract
// (CpuStub), which reports that user mode was reached instead of running it. An import that is not bound stops the
// kernel with its name when it is called.
if (args.Length == 0)
{
    Console.Error.WriteLine("usage: KernelBoot KERNEL.dll [--memory MiB] [--cmdline \"...\"] [--initrd FILE] [--seconds N]");
    return 2;
}

string kernelPath = Path.GetFullPath(args[0]);
long memoryMiB = 256;
string commandLine = "console=hvc0 loglevel=7";
string? initrd = null;
int seconds = 60;
for (int i = 1; i < args.Length - 1; i += 2)
{
    switch (args[i])
    {
        case "--memory":
            memoryMiB = long.Parse(args[i + 1]);
            break;
        case "--cmdline":
            commandLine = args[i + 1];
            break;
        case "--initrd":
            initrd = args[i + 1];
            break;
        case "--seconds":
            seconds = int.Parse(args[i + 1]);
            break;
    }
}

var context = new AssemblyLoadContext("kernel");
var assembly = context.LoadFromAssemblyPath(kernelPath);
// The generated types are in one namespace, whatever the kernel was compiled with as its name
string @namespace = assembly.GetTypes().First(static type => type.Name == "State").Namespace!;
Type Generated(string name) => assembly.GetType($"{@namespace}.{name}", throwOnError: true)!;

using var memory = LinearMemory.Allocate(memoryMiB << 20);
Console.Error.WriteLine($"[host] {Path.GetFileName(kernelPath)}: memory {memoryMiB} MiB ({(memory.IsGuarded ? "guarded" : "not guarded")}), command line \"{commandLine}\"");

var host = new WasiHost(memory, commandLine, initrd is null ? null : File.ReadAllBytes(initrd));
var exports = Generated("Exports");
var switcher = new TaskSwitcher(exports.GetMethod("ret_from_fork")!.CreateDelegate<Action<long, long>>());
Hosts.Wasi = host;
Hosts.Tasks = switcher;
Hosts.Memory = memory;

// Bind every import the kernel left to its host
int bound = 0;
var unbound = new List<string>();
var imports = Generated("Imports");
foreach (var slot in imports.GetFields(BindingFlags.Public | BindingFlags.Static))
{
    int dot = slot.Name.IndexOf('.');
    string module = slot.Name[..dot], name = slot.Name[(dot + 1)..];
    var thunk = imports.GetMethods().First(m => m.Name != "__fill" && ImportNameOf(m, imports) == slot.Name);
    var signature = thunk.GetParameters().Select(p => p.ParameterType).ToArray();
    var provider = module switch
    {
        "wasi_snapshot_preview1" => typeof(WasiImports),
        "unkernel" => typeof(UnkernelImports),
        "rulidot_cpu" => typeof(CpuStub),
        "rulidot_input" => typeof(InputStub),
        "rulidot_net" => typeof(NetStub),
        "rulidot_vsock" => typeof(VsockStub),
        _ => null,
    };
    var method = provider?.GetMethod(name, BindingFlags.Public | BindingFlags.Static, signature);
    if (method is not null && method.ReturnType == thunk.ReturnType)
    {
        slot.SetValue(null, method.MethodHandle.GetFunctionPointer());
        bound++;
    }
    else
    {
        unbound.Add(slot.Name);
    }
}

Console.Error.WriteLine($"[host] imports: {bound} bound, {unbound.Count} left unbound (a call of one stops the kernel and names it)");
if (Environment.GetEnvironmentVariable("KERNELBOOT_LIST_UNBOUND") is not null)
{
    foreach (string name in unbound)
    {
        var thunk = imports.GetMethods().First(m => m.Name != "__fill" && ImportNameOf(m, imports) == name);
        Console.Error.WriteLine($"  {thunk.ReturnType.Name} {name}({string.Join(", ", thunk.GetParameters().Select(p => p.ParameterType.Name))})");
    }
}

Generated("Module").GetMethod("Initialize")!.Invoke(null, [memory]);
var start = exports.GetMethod("_start")!.CreateDelegate<Action>();
var timer = Stopwatch.StartNew();
int exitCode = switcher.RunFirst(start, TimeSpan.FromSeconds(seconds));
Console.Error.WriteLine($"[host] the kernel ran for {timer.Elapsed.TotalSeconds:F1} s and ended with {Hosts.Describe(exitCode)}; {switcher.Switches} task switches, {switcher.TasksStarted} tasks");
return exitCode == Hosts.UserModeReached ? 0 : exitCode;

// The field of an import is named MODULE.NAME and its method after the symbol; they pair up in declaration order
static string ImportNameOf(MethodInfo thunk, Type imports)
{
    var thunks = imports.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => m.Name != "__fill").ToArray();
    var slots = imports.GetFields(BindingFlags.Public | BindingFlags.Static);
    return slots[Array.IndexOf(thunks, thunk)].Name;
}

namespace Rilica.Samples.KernelBoot
{
    /// <summary>What the static import methods reach: the generated code calls static methods.</summary>
    internal static class Hosts
    {
        public const int UserModeReached = 1000, TimedOut = 1001, Trapped = 1002;

        public static WasiHost Wasi = null!;
        public static TaskSwitcher Tasks = null!;
        public static LinearMemory Memory = null!;

        public static string Describe(int code) => code switch
        {
            UserModeReached => "user mode reached (the CPU contract's Run was called: the kernel started a process)",
            TimedOut => "a timeout",
            Trapped => "a trap",
            253 => "a panic (exit 253)",
            _ => $"exit {code}",
        };
    }

    /// <summary>Thrown through the kernel's frames to end the thread of a task, or all of them.</summary>
    internal sealed class KernelExitException(int code) : Exception($"the kernel exited with {code}")
    {
        public int Code { get; } = code;
    }
}
