using System.Numerics;

namespace Rilica.Compiler.Types;

public sealed partial record TypeDescription
{
    /// <summary>
    /// Looks at whether the parts of the description fit together, so that every type that is made of it is one that the runtime
    /// loads: a description may have been written by hand.
    /// </summary>
    /// <exception cref="CompileException">They do not; the message says where.</exception>
    public void Check()
    {
        if (Abi.Pointer != 8)
        {
            throw Wrong("abi", $"pointers of {Abi.Pointer} bytes are not supported");
        }

        foreach (var (name, type) in Types)
        {
            string where = $"types: {name}";
            if (!CType.IsName(name) || CType.IsBasicName(name))
            {
                throw Wrong(where, CType.IsBasicName(name) ? "the name is that of a type which needs no description" : "this is no name of a type");
            }

            switch (type)
            {
                case DescribedRecord record:
                    Check(record, where);
                    break;
                case DescribedEnum enumeration:
                    Check(enumeration, where);
                    break;
                case DescribedFunctionType { Returns: { } returns } function:
                    CheckResult(returns, $"{where}: returns");
                    for (int i = 0; i < function.Parameters.Count; i++)
                    {
                        CheckValue(function.Parameters[i], $"{where}: parameter {i + 1}");
                    }

                    break;
            }
        }

        if (Functions.Keys.FirstOrDefault(Skipped.ContainsKey) is { } twice)
        {
            throw Wrong($"functions: {twice}", "it is in 'skipped' too");
        }

        CheckThatNoneContainsItself();
        foreach (var (name, function) in Functions)
        {
            string where = $"functions: {name}";
            CheckResult(function.Returns, $"{where}: returns");
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < function.Parameters.Count; i++)
            {
                var parameter = function.Parameters[i];
                string whereItIs = $"{where}: parameter {i + 1} '{parameter.Name}'";
                CheckName(parameter.Name, whereItIs);
                if (!names.Add(parameter.Name))
                {
                    throw Wrong(whereItIs, "another parameter has this name");
                }

                CheckValue(parameter.Type, whereItIs);
            }
        }

        foreach (var (name, type) in Variables)
        {
            // (nobody has to know how large one is that is only pointed to)
            if (type is not CType.Named { Name: var named } || !Types.TryGetValue(named, out var described) || described is not DescribedOpaque)
            {
                // (the length of an array need not be known either, whose method points to its first element)
                CheckValueOrArray(type is CType.Array { Count: 0, Element: var element } ? element : type, $"variables: {name}");
            }
        }

        foreach (string name in Constants.Keys)
        {
            CheckName(name, $"constants: '{name}'");
        }
    }

    /// <summary>Looks at a name that the assembly gets as it is: a zero would end it there, so that two names could be one.</summary>
    private void CheckName(string name, string where)
    {
        if (!CType.IsName(name))
        {
            throw Wrong(where, name.Length == 0 ? "it has to have a name" : "this is no name of C");
        }
    }

    private void Check(DescribedRecord record, string where)
    {
        if (!BitOperations.IsPow2(record.Align) || record.Size % record.Align != 0)
        {
            // (the runtime would make it larger, up to a multiple)
            throw Wrong(where, !BitOperations.IsPow2(record.Align) ? $"the alignment {record.Align} is no power of two" : $"the size {record.Size} is no multiple of the alignment {record.Align}");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in record.Fields)
        {
            string whereItIs = $"{where}: field '{field.Name}'";
            CheckName(field.Name, whereItIs);
            if (!names.Add(field.Name))
            {
                throw Wrong(whereItIs, "another field has this name");
            }

            if (record.Omitted.ContainsKey(field.Name))
            {
                throw Wrong(whereItIs, "it is in 'omitted' too");
            }

            CheckValueOrArray(field.Type, whereItIs);
            long size = SizeOf(field.Type);
            if (size == 0)
            {
                throw Wrong(whereItIs, $"'{field.Type}' has no size, which a field of .NET always has: leave the field out");
            }

            if (size > record.Size - field.Offset)
            {
                throw Wrong(whereItIs, $"{size} bytes at {field.Offset} are not within the {record.Size} bytes of the type");
            }

            if (field.Offset + size > LargestField)
            {
                throw Wrong(whereItIs, $"{size} bytes at {field.Offset} are more than a field of .NET can have, or farther away: leave the field out");
            }
        }
    }

    private void Check(DescribedEnum enumeration, string where)
    {
        if (RangeOf(enumeration.Type) is not var (least, most))
        {
            throw Wrong(where, $"an enumeration is of an integer, not of {new CType.Basic(enumeration.Type)}");
        }

        foreach (var (name, value) in enumeration.Members)
        {
            CheckName(name, $"{where}: '{name}'");
            if (value < least || value > most)
            {
                throw Wrong($"{where}: {name}", $"{value} is no value of {new CType.Basic(enumeration.Type)}");
            }
        }
    }

    private void CheckResult(CType type, string where)
    {
        if (type is not CType.Basic { Type: BasicType.Void })
        {
            CheckValue(type, where);
        }
    }

    private void CheckValueOrArray(CType type, string where)
    {
        var element = type;
        while (element is CType.Array array)
        {
            element = array.Count > 0 ? array.Element : throw WithoutLength(type, where);
        }

        CheckValue(element, where);
    }

    /// <summary>Looks at a type of something that has a value: an argument, a result, a field.</summary>
    private void CheckValue(CType type, string where)
    {
        string? problem = type switch
        {
            CType.Array => $"'{type}' is an array, which C passes as a pointer",
            CType.Basic { Type: BasicType.Void } => $"there is no value of '{type}'",
            CType.Named { Name: var name } when Types.TryGetValue(name, out var described) => described switch
            {
                DescribedOpaque => $"there is no value of '{name}', which has no definition",
                DescribedFunctionType => ThereIsNoFunction(name),
                _ => null,
            },
            _ => null,
        };
        if (problem is not null)
        {
            throw Wrong(where, problem);
        }

        // What a pointer points to can be anything that there is
        for (var pointed = type; pointed is not CType.Basic;)
        {
            switch (pointed)
            {
                case CType.Pointer pointer:
                    pointed = pointer.Element;
                    break;
                case CType.Array { Count: 0 }:
                    throw WithoutLength(type, where);
                case CType.Array { Element: CType.Basic { Type: BasicType.Void } and var element }:
                    throw Wrong(where, $"there is no value of '{element}'");
                case CType.Array { Element: CType.Named { Name: var name } } when Types.GetValueOrDefault(name) is DescribedFunctionType:
                    throw Wrong(where, ThereIsNoFunction(name));
                case CType.Array array:
                    pointed = array.Element;
                    break;
                case CType.Named { Name: var name }:
                    if (!Types.ContainsKey(name))
                    {
                        throw Wrong(where, $"there is no type '{name}' in 'types'");
                    }

                    return;
            }
        }

        static string ThereIsNoFunction(string name) => $"there is no value of '{name}', which is a function: a pointer to it is '{name}*'";
    }

    /// <summary>Looks for structures that are in themselves, which only a pointer can lead back to.</summary>
    private void CheckThatNoneContainsItself()
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var within = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in Types.Keys)
        {
            Visit(name);
        }

        void Visit(string name)
        {
            if (done.Contains(name) || Types[name] is not DescribedRecord record)
            {
                return;
            }

            if (!within.Add(name))
            {
                throw Wrong($"types: {name}", "the type contains itself");
            }

            foreach (var field in record.Fields)
            {
                var type = field.Type;
                while (type is CType.Array array)
                {
                    type = array.Element;
                }

                if (type is CType.Named named)
                {
                    Visit(named.Name);
                }
            }

            within.Remove(name);
            done.Add(name);
        }
    }

    /// <summary>Where a field can end at most: the runtime loads no type with a field whose offset or size has more than 27 bits, and keeps some of the numbers.</summary>
    public const long LargestField = (1 << 27) - 8;

    /// <summary>The bytes that a value of a type has, or 0 for what has none.</summary>
    public long SizeOf(CType type) => type switch
    {
        CType.Pointer => Abi.Pointer,

        // (as large as can be if the number has no place for it, which is too large for everything)
        CType.Array array => (long)Int128.Min((Int128)SizeOf(array.Element) * array.Count, long.MaxValue),
        CType.Basic { Type: var basic } => SizeOf(basic),
        CType.Named { Name: var name } => Types[name] switch
        {
            DescribedRecord record => record.Size,
            DescribedEnum enumeration => SizeOf(enumeration.Type),
            _ => 0,
        },
        _ => 0,
    };

    private static int SizeOf(BasicType type) => type switch
    {
        BasicType.Bool or BasicType.I8 or BasicType.U8 => 1,
        BasicType.I16 or BasicType.U16 => 2,
        BasicType.I32 or BasicType.U32 or BasicType.F32 => 4,
        BasicType.I64 or BasicType.U64 or BasicType.F64 => 8,
        _ => 0,
    };

    /// <summary>The least and the greatest value of an integer, or null for what is none.</summary>
    internal static (Int128 Least, Int128 Most)? RangeOf(BasicType type) => type switch
    {
        BasicType.I8 => (sbyte.MinValue, sbyte.MaxValue),
        BasicType.U8 => (byte.MinValue, byte.MaxValue),
        BasicType.I16 => (short.MinValue, short.MaxValue),
        BasicType.U16 => (ushort.MinValue, ushort.MaxValue),
        BasicType.I32 => (int.MinValue, int.MaxValue),
        BasicType.U32 => (uint.MinValue, uint.MaxValue),
        BasicType.I64 => (long.MinValue, long.MaxValue),
        BasicType.U64 => (ulong.MinValue, ulong.MaxValue),
        _ => null,
    };

    private CompileException WithoutLength(CType type, string where) => Wrong(where, $"'{type}' is an array without a length, which only a variable can be");

    private CompileException Wrong(string where, string what) => new($"{Name}: {where}: {what}");
}
