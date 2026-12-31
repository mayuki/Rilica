using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using AssemblyReferenceHandle = System.Reflection.Metadata.AssemblyReferenceHandle;
using ILOpCode = System.Reflection.Metadata.ILOpCode;
using TypeReferenceHandle = System.Reflection.Metadata.TypeReferenceHandle;

namespace Rilica.Compiler;

// The class by which an application runs the program inside of its own process, as often as it likes and several times at once.
// Its state is an object that each run has for itself, of a class that is derived from the host's ProgramInstance: so the host
// knows a run by the object that the program passes to all of its functions.
internal sealed partial class ModuleCompiler
{
    private const string CreateName = "Create", RunThreadName = "RunThread", ReleaseName = "Release";

    private bool IsHosted => Options.Hosted is not null;

    /// <summary>The namespace of what nobody outside sees. (One that is named as the class would hide that from C#.)</summary>
    private static string InnerNamespaceOf(CompilerOptions options) => options.Namespace ?? $"Rilica.Hosted.{options.AssemblyName}";

    /// <summary>A type of the host that runs the program, which has all of them in one namespace.</summary>
    private static ImportBinding TypeOfHost(HostedClass hosted, string name) => new(hosted.HostAssembly, $"{hosted.HostAssembly}.{name}");

    private TypeReferenceHandle HostedType(string name) => HostType(TypeOfHost(Options.Hosted!, name));

    private SigType InstanceSig => SigType.Class(HostedType("ProgramInstance"));

    /// <summary>Whether the functions that an import module is bound to are told for which run of the program they are called.</summary>
    private bool TakesInstance(ImportBinding binding) => Options.Hosted is { } hosted && binding == hosted.Imports;

    /// <summary>Whether an application can run the program.</summary>
    private void CheckHosted()
    {
        if (Options.Hosted is not { } hosted)
        {
            return;
        }

        string? refused =
            Options.Host == HostKind.Rulidot ? "an assembly for Rulidot's host is run by that host, and not by a class of its own" :
            Program.Target != ProgramTarget.AArch64Linux || !UsesHostAddresses ? "only a program for Linux on AArch64 whose pointers are addresses of the host is run by an application" :
            !HasStateArgument ? "a program that an application runs has its state in an object, one for each run" :
            Options.StaticLink ? $"a program that an application runs refers to {hosted.HostAssembly}, whose types the application uses, and has all else in itself without being linked statically" :
            Options.CallbackSlots is > 0 ? "a program that an application runs has no callbacks: nobody but its host calls it" :
            _namespace == hosted.FullName || _namespace.StartsWith(hosted.FullName + ".", StringComparison.Ordinal) ? $"the namespace {_namespace} would hide the class {hosted.FullName}, which has the same name" :
            null;
        if (refused is not null)
        {
            throw new CompileException(refused);
        }

        CheckStartOfProgram(hosted.FullName);
        foreach (string name in (string[])["HostedProgram", "ProgramInstance", "ProgramOptions", "RunningProgram"])
        {
            var type = TypeOfHost(hosted, name);
            if (ReferenceTo(type) is { } reference && reference.FunctionsOf(type.TypeName) is null)
            {
                throw new CompileException($"{reference.Path} has no public type {type.TypeName}, which the program is run by: it is not of this version of Rilica");
            }
        }
    }

    private (TypeDef Class, MethodDef Initializer, MethodDef Create, MethodDef GetProgram, FieldDef Program, List<(MethodDef Method, MethodDef HostMethod)> Calls) _hosted;
    private MethodDef _runInstance = null!, _runThread = null!, _releaseInstance = null!;

    /// <summary>Declares what the host asks of a run, which the class of the state overrides.</summary>
    private void DefineInstance()
    {
        _runInstance = Override(RunName, SigType.Int64);
        _runThread = Override(RunThreadName, SigType.Int64, SigType.Int64);
        _releaseInstance = Override(ReleaseName);

        MethodDef Override(string name, params SigType[] parameters)
        {
            var method = new MethodDef
            {
                Name = name,
                Attributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                Signature = Signature.Method(SigType.Void, parameters, hasThis: true),
            };
            _state.Methods.Add(method);
            return method;
        }
    }

    /// <summary>
    /// Declares the class: <c>Program</c>, which has what there is to know of the program and to do with it, and the same methods as
    /// static ones, so that C# has <c>Ffmpeg.RunAsync(…)</c>.
    /// </summary>
    private void DefineHostedClass()
    {
        if (Options.Hosted is not { } hosted)
        {
            return;
        }

        var type = Writer.DefineType(hosted.Namespace, hosted.Name, StaticClass, ObjectType);
        var programSig = SigType.Class(HostedType("HostedProgram"));
        var program = new FieldDef
        {
            Name = "s_program",
            Attributes = FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly,
            Signature = Signature.Field(programSig),
        };
        type.Fields.Add(program);

        var initializer = DefineTypeInitializer();
        var getter = Define("get_Program", MethodAttributes.Public | MethodAttributes.SpecialName, programSig, []);
        type.Methods.Add(initializer);
        type.Properties.Add(new PropertyDef { Name = "Program", Signature = Signature.Property(programSig), Getter = getter });

        TypeReferenceHandle System(string @namespace, string name) => Writer.GetTypeReference(_systemRuntime, @namespace, name);
        var arguments = (SigType.Generic(System("System.Collections.Generic", "IReadOnlyList`1"), SigType.String), new ParameterDef("arguments"));
        var options = (SigType.Class(HostedType("ProgramOptions")), new ParameterDef("options"));
        var cancellation = (SigType.ValueType(System("System.Threading", "CancellationToken")), new ParameterDef("cancellationToken", IsOptional: true));
        var exitCode = SigType.Generic(System("System.Threading.Tasks", "Task`1"), SigType.Int32);
        var running = SigType.Class(HostedType("RunningProgram"));

        _hosted = (type, initializer, Define(CreateName, _main is null ? MethodAttributes.Private : MethodAttributes.Assembly, InstanceSig, []), getter, program,
        [
            Call("RunAsync", exitCode, arguments, cancellation),
            Call("RunAsync", exitCode, options, cancellation),
            Call("Start", running, options),
        ]);

        MethodDef Define(string name, MethodAttributes attributes, SigType returns, (SigType Type, ParameterDef Definition)[] parameters)
        {
            var method = new MethodDef
            {
                Name = name,
                Attributes = attributes | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = Signature.Method(returns, [.. parameters.Select(static parameter => parameter.Type)]),
                Parameters = [.. parameters.Select(static parameter => parameter.Definition)],
            };
            type.Methods.Add(method);
            return method;
        }

        (MethodDef, MethodDef) Call(string name, SigType returns, params (SigType Type, ParameterDef Definition)[] parameters) =>
            (Define(name, MethodAttributes.Public, returns, parameters),
             new MethodDef
             {
                 Name = name,
                 Attributes = MethodAttributes.Public,
                 Signature = Signature.Method(returns, [.. parameters.Select(static parameter => parameter.Type)], hasThis: true),
             });
    }

    private void EmitHosted(MethodDef initialize)
    {
        if (!IsHosted)
        {
            return;
        }

        // The class
        var program = HostedType("HostedProgram");
        var il = new ILBuilder();
        il.EmitToken(ILOpCode.Ldstr, Writer.GetUserString(Options.AssemblyName), 0, 1);
        il.EmitToken(ILOpCode.Ldftn, _hosted.Create.Token, 0, 1);
        byte[] constructor = Signature.Method(SigType.Void, [SigType.String, SigType.FunctionPointer(_hosted.Create.Signature)], hasThis: true);
        il.EmitToken(ILOpCode.Newobj, Writer.GetMemberReference(program, ".ctor", constructor), 2, 1);
        il.EmitToken(ILOpCode.Stsfld, _hosted.Program.Token, 1, 0);
        il.Emit(ILOpCode.Ret);
        _hosted.Initializer.Body = il.Assemble();

        il = new ILBuilder();
        il.EmitToken(ILOpCode.Call, initialize.Token, 0, 1);
        il.Emit(ILOpCode.Ret);
        _hosted.Create.Body = il.Assemble();

        il = new ILBuilder();
        il.EmitToken(ILOpCode.Ldsfld, _hosted.Program.Token, 0, 1);
        il.Emit(ILOpCode.Ret);
        _hosted.GetProgram.Body = il.Assemble();

        foreach (var (method, hostMethod) in _hosted.Calls)
        {
            il = new ILBuilder();
            il.EmitToken(ILOpCode.Ldsfld, _hosted.Program.Token, 0, 1);
            for (int i = 0; i < method.Parameters.Count; i++)
            {
                il.LoadArgument(i);
            }

            il.EmitToken(ILOpCode.Callvirt, Writer.GetMemberReference(program, hostMethod.Name, hostMethod.Signature), method.Parameters.Count + 1, 1);
            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }

        // What the host asks of a run, and of each of its threads, for which it copies the state of the first one
        il = new ILBuilder();
        EmitBeginThread(il);
        il.LoadArgument(1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadArgument(0);
        il.EmitToken(ILOpCode.Call, _exportMethods.First(e => IsStartOfProgram(e.Export)).Method.Token, 2, 0);
        il.Emit(ILOpCode.Ret);
        _runInstance.Body = il.Assemble();

        // (the method is one of the program's, of one argument and the state: EmitMethodAddress)
        il = new ILBuilder();
        EmitBeginThread(il);
        il.LoadArgument(2);
        il.LoadArgument(0);
        il.LoadArgument(1);
        il.Emit(ILOpCode.Conv_i);
        il.EmitToken(ILOpCode.Calli, CalliToken(new FunctionSignature(CilType.Void, [CilType.I8])), 3, 0);
        il.Emit(ILOpCode.Ret);
        _runThread.Body = il.Assemble();

        il = new ILBuilder();
        il.LoadArgument(0);
        il.EmitToken(ILOpCode.Ldfld, FunctionsField.Token, 1, 1);
        il.EmitToken(ILOpCode.Callvirt, Writer.GetMemberReference(TableType, "Dispose", Signature.Method(SigType.Void, [], hasThis: true)), 1, 0);
        il.LoadArgument(0);
        il.EmitToken(ILOpCode.Ldfld, MemoryField.Token, 1, 1);
        il.LoadConstant(Program.MemoryEnd);
        il.LoadConstant(RoomForTable);
        il.EmitToken(ILOpCode.Call, Ops("ReleaseImage", SigType.Void, SigType.NativeInt, SigType.Int64, SigType.Int64), 3, 0);
        il.Emit(ILOpCode.Ret);
        _releaseInstance.Body = il.Assemble();
    }

    /// <summary>Has the state, which is the first argument, have what is the calling thread's own.</summary>
    private void EmitBeginThread(ILBuilder il)
    {
        if (ThreadPointerField is { } pointer)
        {
            il.LoadArgument(0);
            il.LoadConstant(0L);
            il.EmitToken(ILOpCode.Stfld, pointer.Token, 2, 0);
        }

        if (ThreadLocals is { } template)
        {
            il.LoadArgument(0);
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Ldfld, MemoryField.Token, 1, 1);
            EmitMakeThreadLocals(il, template);
            il.EmitToken(ILOpCode.Stfld, ThreadLocalsField.Token, 2, 0);
        }
    }
}
