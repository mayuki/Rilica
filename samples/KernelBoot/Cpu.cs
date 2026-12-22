using System.Reflection;
using Rilica.Runtime;

namespace Rilica.Samples.KernelBoot;

/// <summary>
/// The kernel's assembly as this host uses it: its exports, called with the state where the kernel was compiled with
/// its state as an object (a kernel for several CPUs), and its imports.
/// </summary>
internal sealed class Kernel
{
    private readonly Type _exports;
    private readonly Type _module;

    public Kernel(Assembly assembly, LinearMemory memory)
    {
        // The generated types are in one namespace, whatever the kernel was compiled with as its name
        string @namespace = assembly.GetTypes().First(static type => type.Name == "State").Namespace!;
        Type Generated(string name) => assembly.GetType($"{@namespace}.{name}", throwOnError: true)!;

        _exports = Generated("Exports");
        _module = Generated("Module");
        Imports = Generated("Imports");
        Memory = memory;
        HasInstances = _module.GetMethod("Attach") is not null;
    }

    public Type Imports { get; }
    public LinearMemory Memory { get; }

    /// <summary>True when each CPU can be an instance of the kernel's code with a state of its own.</summary>
    public bool HasInstances { get; }

    /// <summary>The first instance: the memory gets the kernel's data.</summary>
    public object? Initialize() => _module.GetMethod("Initialize")!.Invoke(null, [Memory]);

    /// <summary>A further instance on the memory that the first initialized.</summary>
    public object Attach() => _module.GetMethod("Attach")!.Invoke(null, [Memory])!;

    /// <summary>An address the kernel exports, or 0.</summary>
    public long ExportedAddress(string name) => _exports.GetField(name)?.GetRawConstantValue() is long address ? address : 0;

    /// <summary>Calls an export on an instance. An exception of the kernel's code comes out as it is.</summary>
    public void Call(object? state, string name, params object[] arguments)
    {
        var method = _exports.GetMethod(name) ?? throw new MissingMethodException($"the kernel exports no '{name}'");
        method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, state is null ? arguments : [.. arguments, state], null);
    }
}

/// <summary>One CPU of the kernel: an instance of its code, and the tasks that run on it.</summary>
internal sealed class Cpu
{
    private readonly Kernel _kernel;
    private readonly object? _state;

    public Cpu(Kernel kernel, int number, object? state, KernelExit exit)
    {
        _kernel = kernel;
        _state = state;
        Number = number;
        Tasks = new TaskSwitcher(this, exit);
    }

    public int Number { get; }
    public TaskSwitcher Tasks { get; }

    /// <summary>The kernel's entry of a task that starts on a fresh stack.</summary>
    public void RetFromFork(long previous, long next) => _kernel.Call(_state, "ret_from_fork", previous, next);

    /// <summary>Starts the CPU with an entry of the kernel as its first task.</summary>
    public void Start(string entry, params object[] arguments) => Tasks.Start(() => _kernel.Call(_state, entry, arguments));
}
