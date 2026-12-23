using System.Text;

namespace Rulidot.Kernel.Modules;

/// <summary>A method that is a read-only file at the root of procfs.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ProcFileAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>A method that runs once when the kernel initializes; what it writes is a line of the kernel's log.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class KernelInitAttribute : Attribute;

/// <summary>A hook: it writes UTF-8 into the buffer and returns the count of bytes, or a negative errno.</summary>
public delegate int KernelCallback(Span<byte> output, long monotonicNanoseconds);

/// <summary>
/// What answers the imports of <c>rulidot_modules</c> for an instance of the kernel: the hooks by their numbers. A
/// name that is null says the hook of that number is one of the kernel's initialization.
/// </summary>
public sealed unsafe class ModuleImports(string?[] names, KernelCallback[] callbacks)
{
    /// <summary>The size of the buffer a hook is given.</summary>
    public const int Capacity = 512;

    private const int Eio = -5;
    private byte* _memory;
    private ulong _size;

    /// <summary>How often the host closed it, for the tests.</summary>
    public int Closed { get; private set; }

    public void Attach(nint memory, ulong size)
    {
        _memory = (byte*)memory;
        _size = size;
    }

    private Span<byte> Buffer(long address) =>
        _memory != null && (ulong)address <= _size && _size - (ulong)address >= Capacity
            ? new Span<byte>(_memory + address, Capacity)
            : throw new InvalidOperationException("the buffer of a hook is outside the kernel's memory");

    public int Option(long address, long size) => 0;

    public int Text(int kind, int index, long address, long size)
    {
        if (kind != 0 || index != 0)
        {
            return -1;
        }

        ReadOnlySpan<byte> description = "C# kernel modules\0"u8;
        description.CopyTo(Buffer(address));
        return description.Length - 1;
    }

    public void Close()
    {
        Closed++;
        Attach(0, 0);
    }

    public void Name(int index, long address)
    {
        var buffer = Buffer(address);
        buffer[Encoding.UTF8.GetBytes(names[index]!, buffer)] = 0;
    }

    public int Invoke(int index, long address, long time)
    {
        var buffer = Buffer(address);
        buffer.Clear();
        try
        {
            // A line of the log ends in a zero, which the hook has no room for; a file's content is as long as it says
            bool isInit = names[index] is null;
            var output = isInit ? buffer[..^1] : buffer;
            int count = callbacks[index](output, time);
            if (count < -4095 || count > output.Length || (isInit && count > 0 && buffer[..count].Contains((byte)0)))
            {
                return Eio;
            }

            if (isInit && count > 0)
            {
                buffer[count] = 0;
            }

            return count;
        }
        catch (Exception)
        {
            return Eio;
        }
    }
}
