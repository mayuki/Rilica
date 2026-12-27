using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

// The entry point of an assembly that is a program by itself.
internal sealed partial class ModuleCompiler
{
    private const string RunName = "Run";

    private MethodDef? _main;

    /// <summary>Whether an export is the start that <c>Main</c> gives the host, which nobody else is to call.</summary>
    private bool IsMain(FunctionExport export) => Options.Main is not null && IsStartOfProgram(export);

    /// <summary>Whether an export is what the C library starts a program with <c>main</c> by.</summary>
    private bool IsStartOfProgram(FunctionExport export) => export.Name == ProgramTargets.StartOf(Program.Target);

    /// <summary>Whether the assembly can be a program: its host is given a function that this program has.</summary>
    private void CheckMain()
    {
        if (Options.Main is not { } main)
        {
            return;
        }

        string? refused =
            Options.Host == HostKind.Rulidot ? "an assembly for Rulidot's host has no entry point: that host starts it" :
            Options.Start is not null ? "a program that runs from an entry point is not started as a library: it has the one start or the other" :
            HasStateArgument ? "a program whose state is an object has no entry point: its host makes the objects, and starts each" :
            null;
        if (refused is not null)
        {
            throw new CompileException(refused);
        }

        CheckStartOfProgram(main.TypeName);
        if (ReferenceTo(main) is { } reference && reference.FunctionsOf(main.TypeName)?.Contains(RunName) != true)
        {
            throw new CompileException($"{reference.Path} has no public type {main.TypeName} with a public static method '{RunName}', which is to run the program");
        }
    }

    /// <summary>Whether the program has the start that its C library has for one with <c>main</c>.</summary>
    /// <param name="caller">The type that is to run it.</param>
    private void CheckStartOfProgram(string caller)
    {
        string start = ProgramTargets.StartOf(Program.Target);
        if (Program.FunctionExports.FirstOrDefault(IsStartOfProgram) is not { } export)
        {
            string startFile = Program.Target == ProgramTarget.AArch64Linux ? "crt1.o" : "crt1-command.o";
            throw new CompileException($"the program exports no function '{start}', which {caller} is to run: a program with a C library is linked with its {startFile}");
        }

        // (what crt1.o takes is the address of the arguments, the environment and the auxiliary vector)
        var type = export.Target.Type;
        bool isStart = Program.Target == ProgramTarget.AArch64Linux ? type.Params is [IR.PointerType] : type.Params is [];
        if (type.IsVarArg || type.Return is not VoidType || !isStart)
        {
            throw new CompileException($"'{start}' is not a function that {caller} can run: it is {type}");
        }
    }

    private void DefineMain()
    {
        if (Options.Main is null)
        {
            return;
        }

        _main = new MethodDef
        {
            Name = "Main",
            Attributes = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(SigType.Int32, [SigType.Array(SigType.String)]),
        };
        Writer.DefineType(_namespace, "Program", StaticClass & ~TypeAttributes.VisibilityMask, ObjectType).Methods.Add(_main);
        Writer.EntryPoint = _main;
    }

    /// <summary>
    /// Has <c>Main</c> call the host with the arguments and with what it needs to run the program. Everything that a
    /// process is to a program is the host's, which is written in C# and can be another (<see cref="CompilerOptions.Main"/>).
    /// </summary>
    private void EmitMain(MethodDef initialize)
    {
        if (_main is null || Options.Main is not { } host)
        {
            return;
        }

        var il = new ILBuilder();
        List<SigType> parameters = [SigType.Array(SigType.String)];
        il.LoadArgument(0);
        if (!UsesHostAddresses)
        {
            // (the memory is the host's to make, since only the host can say how large it may become)
            il.LoadConstant(Program.MemoryEnd);
            parameters.Add(SigType.Int64);
            AddFunction(initialize);
        }

        AddFunction(_exportMethods.First(e => IsMain(e.Export)).Method);
        il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(HostType(host), RunName, Signature.Method(SigType.Int32, parameters)), parameters.Count, 1);
        il.Emit(ILOpCode.Ret);
        _main.Body = il.Assemble();

        void AddFunction(MethodDef method)
        {
            il.EmitToken(ILOpCode.Ldftn, method.Token, 0, 1);
            parameters.Add(SigType.FunctionPointer(method.Signature));
        }
    }
}
