using Microsoft.Extensions.Logging;
using Rilica.IR;
using Rilica.Linker.Script;

namespace Rilica.Linker;

/// <summary>
/// A piece of data the layout places as one: the variables of one module that name the same section, in their order
/// in the module, or one variable in the section its kind and name give it. It is what a data segment of an object
/// file is to a linker of objects.
/// </summary>
internal sealed class InputChunk
{
    public required string Section { get; init; }
    public required Module Module { get; init; }
    public List<(GlobalVariable Variable, long Offset)> Members { get; } = [];
    public int Align { get; set; } = 1;
    public long Size { get; set; }

    public long Address { get; set; } = -1;
    public bool IsPlaced { get; set; }

    /// <summary>The output section of the script that the chunk was placed in.</summary>
    public string? Output { get; set; }
    public bool IsDiscarded { get; set; }
}

/// <summary>Runs a linker script over the chunks of a program and gives each an address.</summary>
/// <param name="boundedSections">The sections whose start and end get a name of their own (<see cref="Linker.SectionStartPrefix"/>).</param>
internal sealed class Layout(
    LinkerScript script, List<InputChunk> chunks, Func<string, long?> programSymbol, IReadOnlySet<string> boundedSections, bool placeOrphans, ILogger logger)
{
    private readonly Dictionary<string, long> _symbols = [];
    private readonly Dictionary<string, (long Address, long Size)> _sections = [];
    private readonly List<OutputSectionRange> _ranges = [];
    private readonly List<(long Address, byte[] Bytes)> _data = [];
    private long _dot;

    /// <summary>The symbols the script defined.</summary>
    public Dictionary<string, long> Symbols => _symbols;

    public List<OutputSectionRange> Sections => _ranges;

    /// <summary>The bytes that <c>BYTE()</c> and its kind store.</summary>
    public List<(long Address, byte[] Bytes)> Data => _data;

    /// <summary>The highest value the location counter reached.</summary>
    public long End { get; private set; }

    public void Run()
    {
        foreach (var command in script.Commands)
        {
            Execute(command, section: null);
        }

        PlaceOrphans();
        End = Math.Max(End, _dot);
    }

    private void Execute(ScriptCommand command, OutputSection? section)
    {
        switch (command)
        {
            case Assignment assignment:
                Assign(assignment);
                break;

            case AssertCommand assert:
                if (Evaluate(assert.Condition) == 0)
                {
                    throw new LinkException($"linker script: {assert.Message}");
                }

                break;

            case OutputSection output:
                ExecuteSection(output);
                break;

            case InputDescription input:
                Place(input, section!);
                break;

            case DataCommand data:
            {
                var bytes = new byte[data.Size];
                ulong value = Evaluate(data.Value);
                for (int i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)(value >> (8 * i));
                }

                _data.Add((_dot, bytes));
                MoveTo(_dot + data.Size);
                break;
            }
        }
    }

    private void ExecuteSection(OutputSection section)
    {
        if (section.Address is not null)
        {
            MoveTo((long)Evaluate(section.Address));
        }

        // The address of an output section is where its first content lies, which the first input description's
        // alignment decides: it is known when the body has run
        long start = _dot;
        long? firstContent = null;
        foreach (var command in section.Commands)
        {
            if (command is InputDescription input)
            {
                if (Place(input, section) && firstContent is null)
                {
                    firstContent = _lastPlacementStart;
                }
            }
            else
            {
                Execute(command, section);
            }
        }

        if (!section.IsDiscard)
        {
            long address = firstContent ?? start;
            _sections[section.Name] = (address, _dot - address);
            _ranges.Add(new OutputSectionRange(section.Name, address, _dot - address));
            if (boundedSections.Contains(section.Name))
            {
                DefineBound(Linker.SectionStartPrefix + section.Name, address);
                DefineBound(Linker.SectionStopPrefix + section.Name, _dot);
            }
        }
    }

    /// <summary>Names a bound of a section, unless the program or the script has that name for something.</summary>
    private void DefineBound(string symbol, long address)
    {
        if (programSymbol(symbol) is null)
        {
            _symbols.TryAdd(symbol, address);
        }
    }

    private long _lastPlacementStart;

    /// <summary>The name that the data of sections the script does not place goes under.</summary>
    public const string OrphanSection = ".orphans";

    /// <summary>Places the chunks an input description matches. False when it matches none.</summary>
    private bool Place(InputDescription input, OutputSection section)
    {
        var matched = new List<InputChunk>();
        foreach (var patterns in input.Sections)
        {
            // The patterns that stand together take, in the order of the link, the chunks that nothing before them
            // took: a chunk of the first module that matches the last of them lies before any of the second module
            int first = matched.Count;
            foreach (var chunk in chunks)
            {
                if (!chunk.IsPlaced && !chunk.IsDiscarded && MatchesAny(patterns.Patterns, chunk.Section) &&
                    (input.FilePattern == "*" || Glob.IsMatch(input.FilePattern, chunk.Module.Name)) &&
                    !MatchesAny(patterns.ExcludedFiles, chunk.Module.Name))
                {
                    chunk.IsPlaced = true;
                    matched.Add(chunk);
                }
            }

            // The sorts are stable: chunks that compare equal keep the order of the link
            if (patterns.Sort != SortOrder.None && matched.Count - first > 1)
            {
                var taken = matched.Skip(first);
                List<InputChunk> sorted = patterns.Sort == SortOrder.ByName
                    ? [.. taken.OrderBy(static c => c.Section, StringComparer.Ordinal)]
                    : [.. taken.OrderByDescending(static c => c.Align)];
                matched.RemoveRange(first, matched.Count - first);
                matched.AddRange(sorted);
            }
        }

        if (matched.Count == 0)
        {
            return false;
        }

        if (section.IsDiscard)
        {
            foreach (var chunk in matched)
            {
                chunk.IsPlaced = false;
                chunk.IsDiscarded = true;
            }

            return false;
        }

        // What one description matches is one segment, aligned as its most aligned chunk
        int align = 1;
        foreach (var chunk in matched)
        {
            align = Math.Max(align, chunk.Align);
        }

        MoveTo(AlignUp(_dot, align));
        _lastPlacementStart = _dot;
        foreach (var chunk in matched)
        {
            chunk.Address = AlignUp(_dot, chunk.Align);
            chunk.Output = section.Name;
            MoveTo(chunk.Address + chunk.Size);
        }

        return true;
    }

    private static bool MatchesAny(List<string> patterns, string name)
    {
        foreach (string pattern in patterns)
        {
            if (Glob.IsMatch(pattern, name))
            {
                return true;
            }
        }

        return false;
    }

    private void PlaceOrphans()
    {
        var orphans = chunks.Where(static c => !c.IsPlaced && !c.IsDiscarded).ToList();
        if (orphans.Count == 0)
        {
            return;
        }

        // A script that names every section has none. One that misses a section would have its data lie after the
        // script's last symbol, where a kernel takes the memory for its own.
        foreach (var group in orphans.GroupBy(static c => c.Section).Take(20))
        {
            logger.LogWarning(
                "The linker script places no section '{Section}' ({Count} chunk(s), first of {Module}); it is placed after everything else",
                group.Key, group.Count(), group.First().Module.Name);
        }

        if (!placeOrphans)
        {
            throw new LinkException($"{orphans.Count} chunk(s) of data are in sections that the linker script does not place (first: '{orphans[0].Section}' of {orphans[0].Module.Name})");
        }

        long start = _dot;
        foreach (var chunk in orphans)
        {
            chunk.Address = AlignUp(_dot, chunk.Align);
            chunk.IsPlaced = true;
            chunk.Output = OrphanSection;
            MoveTo(chunk.Address + chunk.Size);
        }

        _ranges.Add(new OutputSectionRange(OrphanSection, start, _dot - start));
    }

    private void Assign(Assignment assignment)
    {
        ulong value = Evaluate(assignment.Value);
        if (assignment.Operator != AssignmentOperator.Set)
        {
            ulong current = assignment.IsLocationCounter ? (ulong)_dot : (ulong)Lookup(assignment.Symbol);
            value = assignment.Operator switch
            {
                AssignmentOperator.Add => current + value,
                AssignmentOperator.Subtract => current - value,
                AssignmentOperator.Multiply => current * value,
                AssignmentOperator.Divide => value == 0 ? throw new LinkException("linker script: division by zero") : current / value,
                AssignmentOperator.And => current & value,
                AssignmentOperator.Or => current | value,
                AssignmentOperator.ShiftLeft => current << (int)value,
                _ => current >> (int)value,
            };
        }

        if (assignment.IsLocationCounter)
        {
            if ((long)value < _dot)
            {
                throw new LinkException($"linker script: the location counter cannot move backwards (from 0x{_dot:x} to 0x{value:x})");
            }

            MoveTo((long)value);
            return;
        }

        // A symbol the program defines itself keeps the program's definition
        if (programSymbol(assignment.Symbol) is null)
        {
            _symbols[assignment.Symbol] = (long)value;
        }
    }

    private void MoveTo(long address)
    {
        _dot = address;
        End = Math.Max(End, address);
    }

    private static long AlignUp(long value, long align) => align <= 1 ? value : (value + align - 1) / align * align;

    private long Lookup(string symbol)
    {
        if (_symbols.TryGetValue(symbol, out long value))
        {
            return value;
        }

        if (ProgramSymbolAddress(symbol) is { } address)
        {
            return address;
        }

        throw new LinkException($"linker script: symbol '{symbol}' is not defined where it is used");
    }

    /// <summary>The address of a variable of the program, once its chunk is placed.</summary>
    private long? ProgramSymbolAddress(string symbol) => programSymbol(symbol) is { } address && address >= 0 ? address : null;

    private ulong Evaluate(ScriptExpression expression)
    {
        switch (expression)
        {
            case NumberExpression number:
                return number.Value;

            case SymbolExpression symbol:
                return symbol.Name == "." ? (ulong)_dot : (ulong)Lookup(symbol.Name);

            case UnaryExpression unary:
            {
                ulong operand = Evaluate(unary.Operand);
                return unary.Operator switch
                {
                    '-' => 0 - operand,
                    '~' => ~operand,
                    _ => operand == 0 ? 1UL : 0UL,
                };
            }

            case ConditionalExpression conditional:
                return Evaluate(conditional.Condition) != 0 ? Evaluate(conditional.WhenTrue) : Evaluate(conditional.WhenFalse);

            case BinaryExpression binary:
                return EvaluateBinary(binary);

            case CallExpression call:
                return EvaluateCall(call);

            default:
                throw new LinkException("linker script: an expression of an unknown kind");
        }
    }

    private ulong EvaluateBinary(BinaryExpression binary)
    {
        ulong left = Evaluate(binary.Left);

        // The logical operators evaluate their right side only when it decides
        if (binary.Operator == "&&")
        {
            return left != 0 && Evaluate(binary.Right) != 0 ? 1UL : 0UL;
        }

        if (binary.Operator == "||")
        {
            return left != 0 || Evaluate(binary.Right) != 0 ? 1UL : 0UL;
        }

        ulong right = Evaluate(binary.Right);
        return binary.Operator switch
        {
            "+" => left + right,
            "-" => left - right,
            "*" => left * right,
            "/" => right == 0 ? throw new LinkException("linker script: division by zero") : left / right,
            "%" => right == 0 ? throw new LinkException("linker script: division by zero") : left % right,
            "<<" => left << (int)right,
            ">>" => left >> (int)right,
            "&" => left & right,
            "|" => left | right,
            "^" => left ^ right,
            "==" => left == right ? 1UL : 0UL,
            "!=" => left != right ? 1UL : 0UL,
            "<" => left < right ? 1UL : 0UL,
            ">" => left > right ? 1UL : 0UL,
            "<=" => left <= right ? 1UL : 0UL,
            ">=" => left >= right ? 1UL : 0UL,
            _ => throw new LinkException($"linker script: operator '{binary.Operator}'"),
        };
    }

    private ulong EvaluateCall(CallExpression call)
    {
        switch (call.Function)
        {
            case "ALIGN":
            {
                // ALIGN(a) aligns the location counter, ALIGN(e, a) a value
                ulong value = call.Arguments.Count == 2 ? Evaluate(call.Arguments[0]) : (ulong)_dot;
                ulong align = Evaluate(call.Arguments[^1]);
                return (ulong)AlignUp((long)value, (long)align);
            }

            case "MAX":
                return Math.Max(Evaluate(call.Arguments[0]), Evaluate(call.Arguments[1]));
            case "MIN":
                return Math.Min(Evaluate(call.Arguments[0]), Evaluate(call.Arguments[1]));
            case "ABSOLUTE" or "DATA_SEGMENT_END":
                return Evaluate(call.Arguments[0]);
            case "DATA_SEGMENT_ALIGN":
                return (ulong)AlignUp(_dot, (long)Evaluate(call.Arguments[0]));
            case "DATA_SEGMENT_RELRO_END":
                return (ulong)_dot;
            case "LOG2CEIL":
            {
                ulong value = Evaluate(call.Arguments[0]);
                return value <= 1 ? 0UL : (ulong)(64 - System.Numerics.BitOperations.LeadingZeroCount(value - 1));
            }

            case "ADDR" or "LOADADDR":
                return _sections.TryGetValue(call.Name!, out var section)
                    ? (ulong)section.Address
                    : throw new LinkException($"linker script: {call.Function}({call.Name}): no such section before this point");
            case "SIZEOF":
                return _sections.TryGetValue(call.Name!, out var sized) ? (ulong)sized.Size : 0UL;
            case "ALIGNOF":
                return 1;
            case "DEFINED":
                return _symbols.ContainsKey(call.Name!) || programSymbol(call.Name!) is not null ? 1UL : 0UL;
            case "CONSTANT":
                return call.Name switch
                {
                    "MAXPAGESIZE" => 65536,
                    "COMMONPAGESIZE" => 4096,
                    _ => throw new LinkException($"linker script: CONSTANT({call.Name})"),
                };
            case "ASSERT":
            {
                ulong value = Evaluate(call.Arguments[0]);
                return value != 0 ? value : throw new LinkException($"linker script: {call.Message}");
            }

            default:
                throw new LinkException($"linker script: function '{call.Function}'");
        }
    }
}
