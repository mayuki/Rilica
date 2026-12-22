using System.Text;

namespace Rilica.Compiler.Rulidot;

/// <summary>What an export of a description names.</summary>
internal enum ExportKind : byte
{
    Function = 0,
    Global = 3,
}

/// <summary>
/// A program's description for Rulidot's host: a WebAssembly module without its code. The host starts a compiled
/// program by what the module says of it (the memory it asks for, its imports and exports by their numbers, the
/// table's functions, the globals, the initial memory), and reads a kernel's initramfs and command line from the
/// module's custom sections. The format is kept as the container of that; nothing here is WebAssembly's code.
/// </summary>
/// <remarks>
/// It is written as the module of a 64-bit memory and table that a linker for <c>wasm64</c> writes: addresses and
/// the table's offset are 64-bit constants. A function type's number is its position among the types, each type
/// once, which is how the host numbers them for the table's entries.
/// </remarks>
internal sealed class ModuleDescription
{
    private const int PageSize = 65536;

    /// <summary>The function types, each once, in the order of their numbers.</summary>
    public List<FunctionSignature> Types { get; } = [];

    /// <summary>The memory the program asks its host for, in bytes: at least, and at most (null: any amount).</summary>
    public long MemoryMinimum { get; set; }

    public long? MemoryMaximum { get; set; }

    /// <summary>Several instances of the program run on the memory.</summary>
    public bool SharedMemory { get; set; }

    /// <summary>The function imports, in the order of their numbers: module, name, and the number of the type.</summary>
    public List<(string Module, string Name, int Type)> Imports { get; } = [];

    /// <summary>The number of the type of each function the program defines. Their numbers follow the imports'.</summary>
    public List<int> Functions { get; } = [];

    /// <summary>The number of entries of the function table, entry 0 included.</summary>
    public int TableSize { get; set; }

    /// <summary>The functions of the table's entries from entry 1, by their numbers.</summary>
    public List<int> Elements { get; } = [];

    public List<(CilType Type, bool IsMutable, long Value, string? Name)> Globals { get; } = [];

    public List<(string Name, ExportKind Kind, int Index)> Exports { get; } = [];

    /// <summary>The function the host calls once an instance is made, or null.</summary>
    public int? Start { get; set; }

    /// <summary>The initial memory. Passive: the start function puts it there; else the host does.</summary>
    public List<(long Address, byte[] Bytes)> Data { get; } = [];

    public bool IsDataPassive { get; set; }

    /// <summary>The names of all functions, imports first.</summary>
    public List<string> FunctionNames { get; } = [];

    public List<CustomSection> CustomSections { get; } = [];

    /// <summary>The value type of the format that a CIL type of a signature is described as.</summary>
    public static byte ValueType(CilType type) => type switch
    {
        CilType.I4 => 0x7F,
        CilType.I8 => 0x7E,
        CilType.R4 => 0x7D,
        CilType.R8 => 0x7C,

        // A 128-bit integer has no type of the format's own; the vector type is as wide and is no other type's
        CilType.I128 => 0x7B,
        _ => throw new CompileException($"a value of type {type} has no place in a function's signature"),
    };

    public byte[] Write()
    {
        var module = new Buffer();
        module.Bytes("\0asm"u8);
        module.Bytes([1, 0, 0, 0]);

        // Types
        var section = new Buffer();
        section.Unsigned(Types.Count);
        foreach (var type in Types)
        {
            section.Byte(0x60);
            section.Unsigned(type.Parameters.Length);
            foreach (var parameter in type.Parameters)
            {
                section.Byte(ValueType(parameter));
            }

            if (type.Return == CilType.Void)
            {
                section.Unsigned(0);
            }
            else
            {
                section.Unsigned(1);
                section.Byte(ValueType(type.Return));
            }
        }

        module.Section(1, section);

        // Imports: the memory, then the functions
        section = new Buffer();
        section.Unsigned(Imports.Count + 1);
        section.Name("env");
        section.Name("memory");
        section.Byte(0x02);
        long? maximum = MemoryMaximum ?? (SharedMemory ? 1L << 48 : null);
        section.Byte((byte)((maximum is null ? 0 : 1) | (SharedMemory ? 2 : 0) | 4));
        section.Unsigned((MemoryMinimum + PageSize - 1) / PageSize);
        if (maximum is { } most)
        {
            section.Unsigned(most / PageSize);
        }

        foreach (var (importModule, name, type) in Imports)
        {
            section.Name(importModule);
            section.Name(name);
            section.Byte(0x00);
            section.Unsigned(type);
        }

        module.Section(2, section);

        // Functions
        section = new Buffer();
        section.Unsigned(Functions.Count);
        foreach (int type in Functions)
        {
            section.Unsigned(type);
        }

        module.Section(3, section);

        // The table: of functions, of a fixed length, with 64-bit indices
        section = new Buffer();
        section.Unsigned(1);
        section.Byte(0x70);
        section.Byte(0x05);
        section.Unsigned(TableSize);
        section.Unsigned(TableSize);
        module.Section(4, section);

        // Globals
        if (Globals.Count > 0)
        {
            section = new Buffer();
            section.Unsigned(Globals.Count);
            foreach (var (type, isMutable, value, _) in Globals)
            {
                section.Byte(ValueType(type));
                section.Byte((byte)(isMutable ? 1 : 0));
                section.Byte((byte)(type == CilType.I4 ? 0x41 : 0x42));
                section.Signed(type == CilType.I4 ? (int)value : value);
                section.Byte(0x0B);
            }

            module.Section(6, section);
        }

        // Exports
        section = new Buffer();
        section.Unsigned(Exports.Count);
        foreach (var (name, kind, index) in Exports)
        {
            section.Name(name);
            section.Byte((byte)kind);
            section.Unsigned(index);
        }

        module.Section(7, section);

        if (Start is { } start)
        {
            section = new Buffer();
            section.Unsigned(start);
            module.Section(8, section);
        }

        // Elements: one segment that the host puts into the table from entry 1
        section = new Buffer();
        if (Elements.Count == 0)
        {
            section.Unsigned(0);
        }
        else
        {
            section.Unsigned(1);
            section.Unsigned(0);
            section.Byte(0x42);
            section.Signed(1);
            section.Byte(0x0B);
            section.Unsigned(Elements.Count);
            foreach (int function in Elements)
            {
                section.Unsigned(function);
            }
        }

        module.Section(9, section);

        // The number of data segments, then (where the code would be) the data
        section = new Buffer();
        section.Unsigned(Data.Count);
        module.Section(12, section);

        section = new Buffer();
        section.Unsigned(Data.Count);
        foreach (var (address, bytes) in Data)
        {
            if (IsDataPassive)
            {
                section.Unsigned(1);
            }
            else
            {
                section.Unsigned(0);
                section.Byte(0x42);
                section.Signed(address);
                section.Byte(0x0B);
            }

            section.Unsigned(bytes.Length);
            section.Bytes(bytes);
        }

        module.Section(11, section);

        // Names: of the functions, and of the globals that have one
        section = new Buffer();
        section.Name("name");
        var names = new Buffer();
        names.Unsigned(FunctionNames.Count);
        for (int i = 0; i < FunctionNames.Count; i++)
        {
            names.Unsigned(i);
            names.Name(FunctionNames[i]);
        }

        section.Section(1, names);
        names = new Buffer();
        names.Unsigned(Globals.Count(static g => g.Name is not null));
        for (int i = 0; i < Globals.Count; i++)
        {
            if (Globals[i].Name is { } name)
            {
                names.Unsigned(i);
                names.Name(name);
            }
        }

        section.Section(7, names);
        module.Section(0, section);

        foreach (var custom in CustomSections)
        {
            section = new Buffer();
            section.Name(custom.Name);
            section.Bytes(custom.Content);
            module.Section(0, section);
        }

        return module.ToArray();
    }

    /// <summary>Bytes in the encodings of the format.</summary>
    private sealed class Buffer
    {
        private readonly MemoryStream _stream = new();

        public void Byte(byte value) => _stream.WriteByte(value);

        public void Bytes(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

        /// <summary>An unsigned integer in LEB128.</summary>
        public void Unsigned(long value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ulong rest = (ulong)value;
            while (rest >= 0x80)
            {
                _stream.WriteByte((byte)(rest | 0x80));
                rest >>= 7;
            }

            _stream.WriteByte((byte)rest);
        }

        /// <summary>A signed integer in LEB128.</summary>
        public void Signed(long value)
        {
            while (value is < -64 or > 63)
            {
                _stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }

            _stream.WriteByte((byte)(value & 0x7F));
        }

        public void Name(string name)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            Unsigned(bytes.Length);
            Bytes(bytes);
        }

        /// <summary>A section: its number, its length, its content.</summary>
        public void Section(byte id, Buffer content)
        {
            Byte(id);
            Unsigned(content._stream.Length);
            content._stream.WriteTo(_stream);
        }

        public byte[] ToArray() => _stream.ToArray();
    }
}
