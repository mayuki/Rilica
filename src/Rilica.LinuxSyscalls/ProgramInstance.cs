using System.ComponentModel;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// One run of a program inside of an application (<see cref="HostedProgram"/>), as the code that <c>rilica compile --hosted</c>
/// makes knows it: that derives its own class from this one, with all that is the program's while it runs (its data, its function
/// table). It is nothing for others to use.
/// </summary>
/// <remarks>What is abstract here stays as it is, since assemblies that were compiled before have no more than that.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class ProgramInstance
{
    /// <summary>Runs the program's <c>_start_c</c>, which <c>crt1.o</c> has.</summary>
    /// <param name="block">The address of the arguments, the environment and the auxiliary vector.</param>
    public abstract void Run(long block);

    /// <summary>Runs a thread that the program starts, for which this is a state of its own (<see cref="CreateThread"/>).</summary>
    /// <param name="method">The method that it runs, of one argument (<c>rilica.method.address</c>).</param>
    public abstract void RunThread(long method, long argument);

    /// <summary>Gives back what the program had: none of its code runs any more.</summary>
    public abstract void Release();

    /// <summary>What answers the program's system calls.</summary>
    internal LinuxSyscallHost Host { get; set; } = null!;

    /// <summary>
    /// The blocks of the program's <c>malloc</c>, which are freed at its end; null for one that is all of the process, whose end frees
    /// them (<see cref="HostAllocator"/>).
    /// </summary>
    internal ProgramBlocks? Blocks { get; set; }

    /// <summary>
    /// The state of a further thread. It has all in common with this one but what is each thread's own, which the program's code makes
    /// as the thread begins.
    /// </summary>
    internal ProgramInstance CreateThread() => (ProgramInstance)MemberwiseClone();

    /// <summary>Gives everything back that the program had, whether or not it did so itself.</summary>
    internal void GiveBack()
    {
        Blocks?.FreeAll();
        Release();
    }
}
