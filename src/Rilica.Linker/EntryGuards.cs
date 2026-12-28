using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Has no exception of the program's language leave the program: each function by which a host enters one that throws has a
/// landing pad around all of it, for what no function in it has caught.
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
/// </remarks>
internal sealed class EntryGuards
{
    // C++'s functions that a handler begins and ends with, the one that tells what it has caught, and std::terminate
    private const string BeginCatch = "__cxa_begin_catch", EndCatch = "__cxa_end_catch", CaughtType = "__cxa_current_exception_type",
        Terminate = "_ZSt9terminatev", Abort = "abort";

    private readonly PointerType _pointer;
    private readonly Module _module;
    private readonly Func<string, Function?> _find;
    private readonly Dictionary<Function, Function> _exports = new(ReferenceEqualityComparer.Instance);
    private Function? _uncaught, _left;

    /// <param name="module">Where the functions are put that are made.</param>
    /// <param name="find">
    /// Finds a function of the program's by its name, or none. (What ends an exception is not looked for in archives: a program that
    /// has no part of its language's runtime which does it, throws none of that language.)
    /// </param>
    public EntryGuards(Module module, Func<string, Function?> find) => (_module, _pointer, _find) = (module, module.PointerType, find);

    /// <summary>
    /// Has an exception end the program that comes out of a function which only the host calls: the start of the program, of a library
    /// or of a thread. What the function does is another's from now on, which it calls.
    /// </summary>
    public void EndProgramAt(Function function)
    {
        if (!CanBeCalledWithItsArguments(function) || function.Parent == _module)
        {
            return;
        }

        var body = Make(function, function.Name + ".body", function.IsNoInline, function.IsCold, function.Arguments, function.Parent);
        body.Location = function.Location;
        body.SetBlocks([.. function.Blocks]);
        function.Blocks.Clear();
        function.Arguments = ArgumentsAs(function);
        Guard(function, body, _uncaught ??= MakeUncaught());
    }

    /// <summary>
    /// What is exported of a function that the host calls beside the program: a function that calls it, and has an exception that comes
    /// out of it end. (The program's own calls go to the function itself, and the exception through it.)
    /// </summary>
    public void EndExceptionsAt(Function function)
    {
        if (!_exports.ContainsKey(function) && CanBeCalledWithItsArguments(function) && function.Parent != _module)
        {
            var export = Make(function, function.Name + ".export", isNoInline: false, isCold: false, ArgumentsAs(function), _module);
            Guard(export, function, _left ??= MakeLeft());
            _exports.Add(function, export);
        }
    }

    /// <summary>What is exported in the place of a function.</summary>
    public Function ExportOf(Function function) => _exports.GetValueOrDefault(function, function);

    // (one with variable arguments cannot hand them on, and one that was machine code is called with registers)
    private static bool CanBeCalledWithItsArguments(Function function) => !function.FunctionType.IsVarArg && !function.TakesRegisters;

    private static Argument[] ArgumentsAs(Function function) =>
        [.. function.Arguments.Select(static argument => new Argument { Type = argument.Type, Name = argument.Name, Index = argument.Index, Attributes = argument.Attributes })];

    /// <summary>A function of the type of another, and with nothing in it yet.</summary>
    private Function Make(Function like, string name, bool isNoInline, bool isCold, Argument[] arguments, Module module) => Add(
        new Function
        {
            Type = _pointer,
            Name = name,
            FunctionType = like.FunctionType,
            Linkage = Linkage.Internal,
            IsNoReturn = like.IsNoReturn,
            IsNoInline = isNoInline,
            IsCold = isCold,
            SourceFile = like.SourceFile,
            ReturnAttributes = like.ReturnAttributes,
            Arguments = arguments,
        },
        module);

    private static Function Add(Function function, Module module)
    {
        module.Add(function);
        function.Resolved = function;
        return function;
    }

    /// <summary>Has a function call another with its own arguments, and a third one with the exception that comes out of that.</summary>
    private void Guard(Function function, Function called, Function handler)
    {
        BasicBlock start = AddBlock(function), returned = AddBlock(function), pad = AddBlock(function);
        var code = new BlockWriter(_pointer, start);
        var kept = code.Allocate(Unwinder.KeptForPads(_pointer));
        code.Call(Unwinding.Begin, BlockWriter.Nothing);
        var result = code.Call(called, function.Arguments, Array.ConvertAll(function.Arguments, static argument => argument.Attributes));
        code.Branch(code.Call(Unwinding.Landed, BlockWriter.Bit, kept), pad, returned);

        new BlockWriter(_pointer, returned).Return(result.Type is VoidType ? null : result);

        code = new BlockWriter(_pointer, pad);
        code.Call(handler, BlockWriter.Nothing, code.Load(_pointer, kept));
        code.Unreachable();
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
