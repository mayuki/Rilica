using System.Runtime.CompilerServices;

namespace Rilica.Runtime;

/// <summary>
/// What an exported function of a program whose pointers are addresses of the host holds while it runs, where the program
/// keeps something that is one thread's in one place for all of them (a thread-local variable, a register): one thread
/// at a time runs it, and the others wait. The thread that runs it may call another export (from a function of the
/// host's that the program called).
/// </summary>
public sealed class ProgramLock
{
    private readonly Lock _lock = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Enter() => _lock.Enter();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Exit() => _lock.Exit();
}
