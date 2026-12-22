namespace Rilica.Runtime;

/// <summary>
/// Thrown by generated code where the program it was compiled from has no defined behaviour to go on with: code
/// marked unreachable was reached, a call through a pointer found no function of the type called, an import is not
/// bound.
/// </summary>
public sealed class TrapException : Exception
{
    public TrapException(string message)
        : base(message)
    {
    }

    public TrapException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
