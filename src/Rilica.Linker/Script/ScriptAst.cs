namespace Rilica.Linker.Script;

/// <summary>A linker script: the subset of GNU ld's language that lays out data.</summary>
public sealed class LinkerScript
{
    /// <summary>The commands of the script in order; the body of <c>SECTIONS</c> is among them, flattened.</summary>
    public List<ScriptCommand> Commands { get; } = [];
}

public abstract class ScriptCommand;

public enum AssignmentOperator
{
    Set,
    Add,
    Subtract,
    Multiply,
    Divide,
    And,
    Or,
    ShiftLeft,
    ShiftRight,
}

/// <summary><c>symbol = expression;</c>, also of the location counter (<c>.</c>).</summary>
public sealed class Assignment : ScriptCommand
{
    public required string Symbol { get; init; }
    public required AssignmentOperator Operator { get; init; }
    public required ScriptExpression Value { get; init; }

    /// <summary>Inside <c>PROVIDE()</c>: the symbol is defined only when the program refers to it.</summary>
    public bool IsProvide { get; init; }

    public bool IsLocationCounter => Symbol == ".";
}

/// <summary><c>ASSERT(expression, "message")</c> as a command.</summary>
public sealed class AssertCommand : ScriptCommand
{
    public required ScriptExpression Condition { get; init; }
    public required string Message { get; init; }
}

/// <summary><c>name : { ... }</c>; the name <c>/DISCARD/</c> drops what it matches.</summary>
public sealed class OutputSection : ScriptCommand
{
    public required string Name { get; init; }

    /// <summary>The address given before the colon, or null.</summary>
    public ScriptExpression? Address { get; init; }

    public List<ScriptCommand> Commands { get; } = [];

    public bool IsDiscard => Name == "/DISCARD/";
}

public enum SortOrder
{
    None,
    ByName,
    ByAlignment,
}

/// <summary>
/// The patterns of an input description that stand next to each other, as in <c>*(.data .data.*)</c>. They are one:
/// together they take, in the order of the link, the chunks that match any of them, and what they took is sorted as
/// one. A sort and an exclusion of files each begin other patterns, as in <c>*(.a SORT(.b.*) EXCLUDE_FILE(x.o) .c)</c>.
/// </summary>
public sealed class SectionPatterns
{
    public required List<string> Patterns { get; init; }

    /// <summary>How what the patterns took is ordered.</summary>
    public SortOrder Sort { get; init; }

    /// <summary>Patterns of the files that <c>EXCLUDE_FILE</c> keeps these patterns from.</summary>
    public List<string> ExcludedFiles { get; init; } = [];
}

/// <summary><c>*(.data .data.*)</c>: input sections of the files matching a pattern.</summary>
public sealed class InputDescription : ScriptCommand
{
    public required string FilePattern { get; init; }
    public required List<SectionPatterns> Sections { get; init; }
    public bool Keep { get; init; }
}

/// <summary><c>BYTE(e)</c>, <c>SHORT(e)</c>, <c>LONG(e)</c>, <c>QUAD(e)</c>: a value stored at the location counter.</summary>
public sealed class DataCommand : ScriptCommand
{
    public required int Size { get; init; }
    public required ScriptExpression Value { get; init; }
}

public abstract class ScriptExpression;

public sealed class NumberExpression(ulong value) : ScriptExpression
{
    public ulong Value { get; } = value;
}

/// <summary>A symbol, or the location counter (<c>.</c>).</summary>
public sealed class SymbolExpression(string name) : ScriptExpression
{
    public string Name { get; } = name;
}

public sealed class UnaryExpression(char op, ScriptExpression operand) : ScriptExpression
{
    public char Operator { get; } = op;
    public ScriptExpression Operand { get; } = operand;
}

public sealed class BinaryExpression(string op, ScriptExpression left, ScriptExpression right) : ScriptExpression
{
    public string Operator { get; } = op;
    public ScriptExpression Left { get; } = left;
    public ScriptExpression Right { get; } = right;
}

public sealed class ConditionalExpression(ScriptExpression condition, ScriptExpression whenTrue, ScriptExpression whenFalse) : ScriptExpression
{
    public ScriptExpression Condition { get; } = condition;
    public ScriptExpression WhenTrue { get; } = whenTrue;
    public ScriptExpression WhenFalse { get; } = whenFalse;
}

/// <summary>A built-in function: <c>ALIGN</c>, <c>ADDR</c>, <c>SIZEOF</c>, <c>DEFINED</c>, <c>MAX</c>...</summary>
public sealed class CallExpression(string function, IReadOnlyList<ScriptExpression> arguments, string? name = null, string? message = null) : ScriptExpression
{
    public string Function { get; } = function;
    public IReadOnlyList<ScriptExpression> Arguments { get; } = arguments;

    /// <summary>The section or symbol named by <c>ADDR</c>, <c>SIZEOF</c>, <c>DEFINED</c>, <c>CONSTANT</c>...</summary>
    public string? Name { get; } = name;

    /// <summary>The message of <c>ASSERT</c>.</summary>
    public string? Message { get; } = message;
}

public sealed class ScriptException(string message) : Exception(message);
