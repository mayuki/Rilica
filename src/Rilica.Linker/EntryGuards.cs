using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Has no exception of the program's language leave the program: what a host calls in the place of a function of one that throws is
/// another, which calls that and has a landing pad for what no function has caught.
/// </summary>
/// <remarks>
/// <para>
/// Natively <c>_Unwind_RaiseException</c> returns to the language's runtime where nobody takes an exception, and that ends the
/// program (<c>std::terminate</c>). Here it is known only when the exception has passed every function. So it is there that the
/// program ends, if it is the program or a thread of its own that the host has started.
/// </para>
/// <para>
/// A function of a library is called by whoever uses it, who can catch the exception as one of .NET. The program's own has come to
/// its end then, as behind a <c>catch</c>: else the runtime would count it among those that are on their way, for ever.
/// </para>
/// <para>
/// All of it is code of the program, as if the landing pads had been written in it, and nothing that a host has a part in. So it is
/// the same in every host, and what comes here of another program's exceptions goes on.
/// </para>
/// <para>
/// The program's own calls, and its pointers, are to the function itself: an exception that comes out of that is one for whoever
/// has called it.
/// </para>
/// </remarks>
internal sealed class EntryGuards
{
    // C++'s functions that a handler begins and ends with, the one that tells what it has caught, and std::terminate
    private const string BeginCatch = "__cxa_begin_catch", EndCatch = "__cxa_end_catch", CaughtType = "__cxa_current_exception_type",
        Terminate = "_ZSt9terminatev", Abort = "abort";

    // The function by which code reads the stack pointer of a program with a stack of its own (Function.IsRegisterAccessor)
    private const string StackPointer = "rilica.global.get.__stack_pointer";

    private readonly PointerType _pointer;
    private readonly Module _module;
    private readonly bool _hasStack;
    private readonly Func<string, Function?> _find;
    private readonly Dictionary<Function, Function> _starts = new(ReferenceEqualityComparer.Instance), _exports = new(ReferenceEqualityComparer.Instance);
    private Function? _uncaught, _left;

    /// <param name="module">Where the functions are put that are made.</param>
    /// <param name="hasStack">Whether the program has a stack of its own, and not that of the thread that runs it.</param>
    /// <param name="find">
    /// Finds a function of the program's by its name, or none. (What ends an exception is not looked for in archives: a program that
    /// has no part of its language's runtime which does it, throws none of that language.)
    /// </param>
    public EntryGuards(Module module, bool hasStack, Func<string, Function?> find) =>
        (_module, _pointer, _hasStack, _find) = (module, module.PointerType, hasStack, find);

    /// <summary>
    /// What the host calls for a function that a program, a library or a thread starts with: an exception that comes out of it ends
    /// the program.
    /// </summary>
    public Function StartOf(Function function) => _starts.GetValueOrDefault(function) ?? Guard(function, ".start", _starts, _uncaught ??= MakeUncaught());

    /// <summary>What the host calls for a function that is exported: an exception that comes out of it ends, and the host has one of its own.</summary>
    public Function ExportOf(Function function) => _exports.GetValueOrDefault(function) ?? Guard(function, ".export", _exports, _left ??= MakeLeft());

    // (one with variable arguments cannot hand them on, and one that was machine code is called with registers)
    private static bool CanBeCalledWithItsArguments(Function function) => !function.FunctionType.IsVarArg && !function.TakesRegisters;

    private static Function Add(Function function, Module module)
    {
        module.Add(function);
        function.Resolved = function;
        return function;
    }

    /// <summary>Makes a function that calls another with its own arguments, and a third one with the exception that comes out of that.</summary>
    private Function Guard(Function called, string suffix, Dictionary<Function, Function> made, Function handler)
    {
        if (!CanBeCalledWithItsArguments(called) || called.Parent == _module)
        {
            return called;
        }

        var function = Add(
            new Function
            {
                Type = _pointer,
                Name = called.Name + suffix,
                FunctionType = called.FunctionType,
                Linkage = Linkage.Internal,
                IsNoReturn = called.IsNoReturn,
                SourceFile = called.SourceFile,
                ReturnAttributes = called.ReturnAttributes,
                Arguments =
                [
                    .. called.Arguments.Select(static argument =>
                        new Argument { Type = argument.Type, Name = argument.Name, Index = argument.Index, Attributes = argument.Attributes }),
                ],
            },
            _module);
        made.Add(called, function);

        BasicBlock start = AddBlock(function), returned = AddBlock(function), pad = AddBlock(function);
        var code = new BlockWriter(_pointer, start);
        var kept = PlaceForException(code);
        code.Call(Unwinding.Begin, BlockWriter.Nothing);
        var result = code.Call(called, function.Arguments, Array.ConvertAll(function.Arguments, static argument => argument.Attributes));
        code.Branch(code.Call(Unwinding.Landed, BlockWriter.Bit, kept), pad, returned);

        new BlockWriter(_pointer, returned).Return(result.Type is VoidType ? null : result);

        code = new BlockWriter(_pointer, pad);
        code.Call(handler, BlockWriter.Nothing, code.Load(_pointer, kept));
        code.Unreachable();
        return function;
    }

    /// <summary>
    /// Where the pad finds the exception. In a program with a stack of its own that is behind the end of the stack: a frame there
    /// would be given back when the called function returns, and with it what that one has taken from the stack for the host. Nothing
    /// else is written there after the exception has passed the functions that it left, until the pad has read it.
    /// </summary>
    private Value PlaceForException(BlockWriter code)
    {
        var type = Unwinder.KeptForPads(_pointer);
        return _hasStack
            ? code.Offset(code.Call(StackPointer, _pointer), BlockWriter.Number(BlockWriter.Long, -type.Size))
            : code.Allocate(type);
    }

    private static BasicBlock AddBlock(Function function) => function.AddBlock(new BasicBlock { Type = new LabelType() });

    private (Function Function, BlockWriter Code) MakeHandler(string name)
    {
        var function = Add(
            new Function
            {
                Type = _pointer,
                Name = name,
                FunctionType = new FunctionType { Return = BlockWriter.Nothing, Params = [_pointer] },
                Linkage = Linkage.Internal,
                IsNoReturn = true,
                IsNoInline = true,
                IsCold = true,
                Arguments = [new Argument { Type = _pointer, Index = 0 }],
            },
            _module);
        return (function, new BlockWriter(_pointer, AddBlock(function)));
    }

    /// <summary>
    /// Ends the program for an exception, as C++ does where nothing catches it: what was thrown is the one that is being handled, by
    /// which a handler of <c>std::terminate</c> tells what it was. Whatever returns, the program does not go on.
    /// </summary>
    private Function MakeUncaught()
    {
        var (function, code) = MakeHandler("__rilica_unwind_uncaught");
        if (_find(BeginCatch) is { } begin && _find(Terminate) is { } terminate)
        {
            code.Call(begin, _pointer, function.Arguments[0]);
            code.Call(terminate, BlockWriter.Nothing);
        }

        if (_find(Abort) is { } abort)
        {
            code.Call(abort, BlockWriter.Nothing);
        }

        code.Call("llvm.trap", BlockWriter.Nothing);
        code.Unreachable();
        return function;
    }

    /// <summary>Ends an exception, and throws one of .NET's to the host that says which it was.</summary>
    private Function MakeLeft()
    {
        var (function, code) = MakeHandler("__rilica_unwind_left");
        var unnamed = new GlobalVariable
        {
            Type = _pointer,
            Name = "rilica.unwind.unnamed",
            ValueType = BlockWriter.Byte,
            Initializer = BlockWriter.Number(BlockWriter.Byte, 0),
            Linkage = Linkage.Internal,
            IsConstant = true,
            Align = 1,
        };
        _module.Add(unnamed);
        unnamed.Resolved = unnamed;
        Value exception = function.Arguments[0];
        if (_find(BeginCatch) is not { } begin || _find(EndCatch) is not { } end)
        {
            code = Unwinder.Delete(function, _pointer, code, exception);
            code.Call(Unwinding.Left, BlockWriter.Nothing, unnamed);
            code.Unreachable();
            return function;
        }

        // The name of a type is behind the pointer to its functions, in every std::type_info. It is there also when the exception
        // is not any more
        var name = code.Allocate(_pointer);
        code.Store(unnamed, name);
        code.Call(begin, _pointer, exception);
        if (_find(CaughtType) is { } typeOf)
        {
            BasicBlock known = AddBlock(function), after = AddBlock(function);
            var type = code.Call(typeOf, _pointer);
            code.Branch(code.AreEqual(type, new ConstantNull { Type = _pointer }), after, known);
            code = new BlockWriter(_pointer, known);
            code.Store(code.Load(_pointer, type, _pointer.Bits / 8), name);
            code.Branch(after);
            code = new BlockWriter(_pointer, after);
        }

        code.Call(end, BlockWriter.Nothing);
        code.Call(Unwinding.Left, BlockWriter.Nothing, code.Load(_pointer, name));
        code.Unreachable();
        return function;
    }
}
