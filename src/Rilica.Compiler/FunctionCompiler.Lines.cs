using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Which line of the source the code of a method is from: the sequence points of its Portable PDB, by which a stack
/// trace names a C file and a line for a frame of the method.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here changes the code. A place of the code is marked while it is emitted, and the assembled code says
/// at which offset each mark is.
/// </para>
/// <para>
/// There is one line for a statement: the code from one place where the evaluation stack is empty to the next,
/// which is an instruction that is not kept on the stack with the operands that are. The JIT says where in the CIL
/// a place of the machine code is from only for such places, so a line for less than a statement would not be
/// looked up by a stack trace.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    // What the marks in the code stand for, by their numbers: a line, or null for code of no line. Null when the
    // lines are not written
    private List<DebugLocation?>? _marks;

    // The line of the code that is being emitted, as the last mark has it
    private DebugLocation? _markedLine;

    /// <summary>The line an instruction is said to be from, or null when the IR names none that a PDB can hold.</summary>
    private DebugLocation? LineOf(Instruction instruction)
    {
        var location = instruction.Location;
        if (location is not null && _module.Options.InlinedLines == InlinedLines.Caller)
        {
            location = location.Outermost;
        }

        return IsLine(location) ? location : null;
    }

    private static bool IsLine(DebugLocation? location) =>
        location is { File: not null, Line: > 0 and < 0x20000000 and not 0xFEEFEE };

    private static bool IsSameLine(DebugLocation a, DebugLocation b) =>
        a.Line == b.Line && (ReferenceEquals(a.File, b.File) || a.File!.Path == b.File!.Path);

    /// <summary>
    /// The line of a statement: that of the call in it, and of the instruction that ends it when it calls nothing.
    /// A frame of a stack trace is at a call, or at what stopped the program, and the two are seldom of one
    /// statement: where a call's result is returned by the line after it (<c>err = f(x); return err;</c>), the
    /// statement is the return with the call as its operand, and the frame is at the call.
    /// </summary>
    private DebugLocation? LineOfStatement(Instruction root) =>
        (LastCallOf(root) is { } call ? LineOf(call) : null) ?? LineOf(root);

    /// <summary>The call of a statement that runs last: the instruction itself, or the last among the operands that are kept on the stack for it.</summary>
    private CallInst? LastCallOf(Instruction instruction)
    {
        if (instruction is CallInst call && IsRealCall(call))
        {
            return call;
        }

        for (int i = instruction.Operands.Length - 1; i >= 0; i--)
        {
            if (OperandOf(instruction, i) is Instruction operand && _inlined[operand.Id] && LastCallOf(operand) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Marks the code that follows as that of a statement's line, where it is another line than that of the code before it.</summary>
    /// <param name="root">The instruction that ends the statement: the one that is not kept on the stack.</param>
    /// <param name="atBlockStart">True for the first code of a block.</param>
    private void MarkLine(Instruction root, bool atBlockStart)
    {
        if (_marks is null)
        {
            return;
        }

        var line = LineOfStatement(root);
        if (line is null)
        {
            // Code of no line of its own (the C compiler made one of what was on several) goes with the line before
            // it. Not where a block begins: the code before it there is not what ran before it, and its line would
            // be a wrong one that looks right. There it is of the line the function is defined at, which says
            // the function and no more
            if (!atBlockStart)
            {
                return;
            }

            line = IsLine(_function.Location) ? _function.Location : null;
        }

        if (line is null ? _markedLine is not null : _markedLine is null || !IsSameLine(line, _markedLine))
        {
            Mark(line);
        }
    }
    private void Mark(DebugLocation? line, ILBuilder? il = null)
    {
        (il ?? _il).Mark(_marks!.Count);
        _marks.Add(line);
        _markedLine = line;
    }

    /// <summary>
    /// The sequence points of the assembled code: one at an offset (of several marks at one, for code that emitted
    /// nothing between them, the last), none that says what the one before it says, and none behind the code (of what is never reached).
    /// </summary>
    private SequencePoint[]? SequencePointsOf(ILBody body)
    {
        if (_marks is null || body.Marks.Length == 0)
        {
            return null;
        }

        var points = new List<SequencePoint>(body.Marks.Length);
        bool any = false;
        foreach (var (offset, id) in body.Marks)
        {
            if (offset == body.Code.Length)
            {
                break;
            }

            var line = _marks[id];
            var point = line is null
                ? new SequencePoint(offset, null, 0, 0)
                : new SequencePoint(offset, line.File!.Path, line.Line, Math.Clamp(line.Column, 1, 0xFFFE));
            if (points.Count > 0 && points[^1].Offset == offset)
            {
                points.RemoveAt(points.Count - 1);
            }

            if (points.Count > 0 && points[^1] with { Offset = offset, Column = point.Column } == point)
            {
                continue;
            }

            // (Code of no line before any line says nothing)
            if (line is null && points.Count == 0)
            {
                continue;
            }

            points.Add(point);
            any |= line is not null;
        }

        return any ? [.. points] : null;
    }
}
