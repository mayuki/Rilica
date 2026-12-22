using System.Text;

namespace Rilica.TestSupport;

/// <summary>
/// The description of a program compiled for Rulidot's host (the resource <c>Wasm.Module</c>: a WebAssembly module
/// without code), read back as the host reads it: what a test asks of it, and what <see cref="RulidotProgram"/>
/// makes an instance by.
/// </summary>
public sealed class RulidotDescription
{
    public sealed record FunctionType(byte[] Parameters, byte[] Results);

    public sealed record FunctionImport(string Module, string Name, int Type);

    public sealed record Global(byte Type, bool IsMutable, long Initial);

    public sealed record Export(string Name, byte Kind, int Index);

    public sealed record DataSegment(bool IsPassive, long Address, byte[] Bytes);

    public const byte I32 = 0x7F, I64 = 0x7E, F32 = 0x7D, F64 = 0x7C, V128 = 0x7B;
    public const byte FunctionKind = 0, GlobalKind = 3;

    public List<FunctionType> Types { get; } = [];
    public List<FunctionImport> Imports { get; } = [];

    /// <summary>The memory the program imports: its flags (1 a maximum, 2 shared, 4 64-bit), and its least and most pages.</summary>
    public (byte Flags, long Minimum, long? Maximum) Memory { get; private set; }

    /// <summary>The type of each function the program defines.</summary>
    public List<int> Functions { get; } = [];

    public int TableSize { get; private set; }
    public List<Global> Globals { get; } = [];
    public List<Export> Exports { get; } = [];
    public int? Start { get; private set; }

    /// <summary>The table's entry that the first element goes to, and the functions of the entries from there.</summary>
    public long ElementOffset { get; private set; }

    public List<int> Elements { get; } = [];
    public List<DataSegment> Data { get; } = [];
    public Dictionary<int, string> FunctionNames { get; } = [];
    public Dictionary<int, string> GlobalNames { get; } = [];
    public Dictionary<string, byte[]> CustomSections { get; } = new(StringComparer.Ordinal);

    /// <summary>The numbers of the sections, in the order they are in.</summary>
    public List<byte> Sections { get; } = [];

    public int FunctionCount => Imports.Count + Functions.Count;

    /// <summary>The type of a function by its number, imports first.</summary>
    public FunctionType TypeOf(int function) => Types[function < Imports.Count ? Imports[function].Type : Functions[function - Imports.Count]];

    public static RulidotDescription Parse(byte[] module)
    {
        var description = new RulidotDescription();
        var reader = new Reader(module);
        if (!reader.Bytes(8).SequenceEqual<byte>([0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0]))
        {
            throw new InvalidDataException("no WebAssembly module");
        }

        while (!reader.AtEnd)
        {
            byte id = reader.Byte();
            int size = checked((int)reader.Unsigned());
            var section = new Reader(reader.Bytes(size).ToArray());
            description.Sections.Add(id);
            switch (id)
            {
                case 0:
                {
                    string name = section.Name();
                    if (name == "name")
                    {
                        description.ReadNames(section);
                    }
                    else
                    {
                        description.CustomSections[name] = section.Rest();
                    }

                    break;
                }

                case 1:
                    for (long n = section.Count(); n > 0; n--)
                    {
                        if (section.Byte() != 0x60)
                        {
                            throw new InvalidDataException("a type that is no function's");
                        }

                        byte[] parameters = section.Bytes(checked((int)section.Unsigned())).ToArray();
                        byte[] results = section.Bytes(checked((int)section.Unsigned())).ToArray();
                        description.Types.Add(new FunctionType(parameters, results));
                    }

                    break;

                case 2:
                    for (long n = section.Count(); n > 0; n--)
                    {
                        string module_ = section.Name(), name = section.Name();
                        byte kind = section.Byte();
                        if (kind == 0)
                        {
                            description.Imports.Add(new FunctionImport(module_, name, checked((int)section.Unsigned())));
                        }
                        else if (kind == 2 && module_ == "env" && name == "memory")
                        {
                            byte flags = section.Byte();
                            long minimum = (long)section.Unsigned();
                            description.Memory = (flags, minimum, (flags & 1) != 0 ? (long)section.Unsigned() : null);
                        }
                        else
                        {
                            throw new InvalidDataException($"an import of kind {kind}");
                        }
                    }

                    break;

                case 3:
                    for (long n = section.Count(); n > 0; n--)
                    {
                        description.Functions.Add(checked((int)section.Unsigned()));
                    }

                    break;

                case 4:
                {
                    if (section.Unsigned() != 1 || section.Byte() != 0x70 || section.Byte() != 0x05)
                    {
                        throw new InvalidDataException("not one table of functions with 64-bit indices and a fixed length");
                    }

                    long minimum = (long)section.Unsigned(), maximum = (long)section.Unsigned();
                    if (minimum != maximum)
                    {
                        throw new InvalidDataException("a table that grows");
                    }

                    description.TableSize = checked((int)minimum);
                    break;
                }

                case 6:
                    for (long n = section.Count(); n > 0; n--)
                    {
                        byte type = section.Byte();
                        bool isMutable = section.Byte() != 0;
                        description.Globals.Add(new Global(type, isMutable, section.Constant()));
                    }

                    break;

                case 7:
                    for (long n = section.Count(); n > 0; n--)
                    {
                        string name = section.Name();
                        description.Exports.Add(new Export(name, section.Byte(), checked((int)section.Unsigned())));
                    }

                    break;

                case 8:
                    description.Start = checked((int)section.Unsigned());
                    break;

                case 9:
                {
                    long segments = (long)section.Unsigned();
                    if (segments > 1 || (segments == 1 && section.Unsigned() != 0))
                    {
                        throw new InvalidDataException("not one active element segment");
                    }

                    if (segments == 1)
                    {
                        description.ElementOffset = section.Constant();
                        for (long n = section.Count(); n > 0; n--)
                        {
                            description.Elements.Add(checked((int)section.Unsigned()));
                        }
                    }

                    break;
                }

                case 11:
                    for (long n = section.Count(); n > 0; n--)
                    {
                        bool isPassive = section.Unsigned() switch
                        {
                            0 => false,
                            1 => true,
                            var flag => throw new InvalidDataException($"a data segment of kind {flag}"),
                        };
                        long address = isPassive ? 0 : section.Constant();
                        description.Data.Add(new DataSegment(isPassive, address, section.Bytes(checked((int)section.Unsigned())).ToArray()));
                    }

                    break;

                case 12:
                    break;

                default:
                    throw new InvalidDataException($"section {id}, which a description does not have");
            }
        }

        return description;
    }

    private void ReadNames(Reader section)
    {
        while (!section.AtEnd)
        {
            byte kind = section.Byte();
            var names = new Reader(section.Bytes(checked((int)section.Unsigned())).ToArray());
            var into = kind switch { 1 => FunctionNames, 7 => GlobalNames, _ => null };
            if (into is null)
            {
                continue;
            }

            for (long n = names.Count(); n > 0; n--)
            {
                int index = checked((int)names.Unsigned());
                into[index] = names.Name();
            }
        }
    }

    private sealed class Reader(byte[] data)
    {
        private int _position;

        public bool AtEnd => _position >= data.Length;

        public byte Byte() => data[_position++];

        public ReadOnlySpan<byte> Bytes(int count)
        {
            var bytes = data.AsSpan(_position, count);
            _position += count;
            return bytes;
        }

        public byte[] Rest() => data[_position..];

        public ulong Unsigned()
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = Byte();
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }
        }

        /// <summary>The number of entries that follow.</summary>
        public long Count() => checked((long)Unsigned());

        public long Signed()
        {
            long value = 0;
            int shift = 0;
            while (true)
            {
                byte b = Byte();
                value |= (long)(b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) == 0)
                {
                    return shift < 64 && (b & 0x40) != 0 ? value | (-1L << shift) : value;
                }
            }
        }

        public string Name() => Encoding.UTF8.GetString(Bytes(checked((int)Unsigned())));

        /// <summary>A constant expression: one constant, and the end.</summary>
        public long Constant()
        {
            byte opcode = Byte();
            if (opcode is not (0x41 or 0x42))
            {
                throw new InvalidDataException($"an expression that is no integer constant (0x{opcode:x2})");
            }

            long value = Signed();
            if (Byte() != 0x0B)
            {
                throw new InvalidDataException("an expression of more than a constant");
            }

            return value;
        }
    }
}
