using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Rilica.Compiler.Emit;
using Rilica.Compiler.Rulidot;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// The assembly as Rulidot's host starts one: the shape its own compiler of WebAssembly writes, so that the host
/// need not know which compiler an assembly is of.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>Wasm.State</c>: the memory, the table, the globals by their numbers, a delegate for each import, and the
/// methods that call the imports; static, or an object that every function takes last.</item>
/// <item><c>Wasm.F0</c>, <c>Wasm.F1</c>, ...: the functions, as for any host.</item>
/// <item><c>Wasm.Binding</c>: the host's <c>WasmBinding</c> for this code. The host sets and reads the state, binds
/// the imports, fills the table and takes the exports through it, by numbers.</item>
/// <item><c>Wasm.Stub</c>: what an import that the host does not serve is bound to.</item>
/// <item>The resource <c>Wasm.Module</c>: the description that gives the numbers their meaning
/// (<see cref="ModuleDescription"/>), and the literal fields of <c>Wasm.State</c> that say what was compiled.</item>
/// </list>
/// </remarks>
internal sealed partial class ModuleCompiler
{
    private const string RulidotNamespace = "Wasm";
    private const string RulidotExecution = "Rulidot.Runtime.Execution";

    /// <summary>The name of the function that puts the initial memory of a shared memory there, as wasm-ld names it.</summary>
    private const string InitMemoryName = "__wasm_init_memory";

    private readonly AssemblyReferenceHandle _rulidotRuntime;
    private readonly Dictionary<string, DelegateType?> _delegateTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AssemblyReferenceHandle> _providerAssemblies = new(StringComparer.Ordinal);

    /// <summary>A delegate type of the framework that calls a function of a signature: an <c>Action</c> or a <c>Func</c>.</summary>
    private sealed record DelegateType(SigType Sig, int TypeToken, int InvokeToken, int ConstructorToken, string Key);

    /// <summary>A global of the description: a register global, or an address that the program makes known.</summary>
    private sealed record GlobalSlot(FieldDef Field, CilType Type, bool IsMutable, long Initial, string? Name);

    private sealed record ImportSlot(
        ImportedFunction Import, FunctionSignature Signature, DelegateType Delegate, FieldDef Field, MethodDef Wrapper, ImportProvider? Provider, ProviderMethod? Method);

    private void CompileForRulidot(Stream output)
    {
        var timer = Stopwatch.StartNew();
        if (PointerType != CilType.I8)
        {
            // (the description is written as the module of a 64-bit memory and table, which is what the host's kernels are)
            throw new CompileException("an assembly for Rulidot's host is made of a program of 64-bit pointers (wasm64)");
        }

        CheckSignatures();
        CheckCalls();
        var rulidot = Options.Rulidot!;
        var description = new ModuleDescription
        {
            MemoryMinimum = Program.MemoryEnd,
            MemoryMaximum = Program.MaxMemory,
            SharedMemory = Program.SharedMemory,
            TableSize = TableSize,
            IsDataPassive = Program.SharedMemory,
        };

        // ---- What is referenced ----
        byte[] frameworkToken = [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a];
        var collections = Writer.AddAssemblyReference("System.Collections", new Version(10, 0, 0, 0), [.. frameworkToken]);
        var bindingBase = Writer.GetTypeReference(_rulidotRuntime, RulidotExecution, "WasmBinding");
        var functionTable = Writer.GetTypeReference(_rulidotRuntime, RulidotExecution, "FunctionTable");
        var trapException = Writer.GetTypeReference(_rulidotRuntime, RulidotExecution, "WasmTrapException");
        var delegateBase = SigType.Class(Writer.GetTypeReference(_systemRuntime, "System", "Delegate"));
        var typeType = Writer.GetTypeReference(_systemRuntime, "System", "Type");
        var bytes = SigType.Array(SigType.UInt8);
        var addresses = SigType.Array(SigType.NativeInt);
        var opened = SigType.Generic(
            Writer.GetTypeReference(collections, "System.Collections.Generic", "Dictionary`2"), SigType.String, SigType.Object);

        // ---- The state ----
        var stateConstructor = DefineState();
        MemoryField = AddStateField("Mem", SigType.Pointer(SigType.UInt8));
        MemorySizeField = AddStateField("MemSize", SigType.UInt64);
        FieldDef[] limits =
        [
            AddStateField("MemLimit1", SigType.UInt64),
            AddStateField("MemLimit2", SigType.UInt64),
            AddStateField("MemLimit4", SigType.UInt64),
            AddStateField("MemLimit8", SigType.UInt64),
        ];
        MaskField = AddStateField("MemMask", SigType.UInt64);
        TableField = AddStateField("Table", SigType.NativeInt);
        FunctionsField = AddStateField("Functions", SigType.Class(functionTable));
        var passiveData = AddStateField("PassiveData", SigType.Array(bytes));
        BarrierField = AddStateField("Barrier", SigType.Int32);

        // The globals: those the program's code has (the stack pointer first), then the addresses it makes known
        ScanRegisterGlobals();
        var globals = new List<GlobalSlot>();
        foreach (var global in _registerGlobalOrder)
        {
            long initial = global.Name == StackPointerName && Program.ScriptSymbols.TryGetValue(StackPointerName, out long stack) ? stack : 0;
            globals.Add(new GlobalSlot(global.Field, global.Type, IsMutable: true, initial, global.Name));
        }

        var exportedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var export in Program.AddressExports)
        {
            if (exportedNames.Add(export.Name))
            {
                description.Exports.Add((export.Name, ExportKind.Global, globals.Count));
                globals.Add(new GlobalSlot(AddStateField($"G{globals.Count}", SigType.Int64), CilType.I8, IsMutable: false, export.Address, null));
            }
        }

        foreach (var global in globals)
        {
            description.Globals.Add((global.Type, global.IsMutable, global.Initial, global.Name));
        }

        // ---- The imports: a delegate that the host sets, or the method of a provider's object ----
        var providers = new Dictionary<string, ImportProvider>(StringComparer.Ordinal);
        foreach (var provider in rulidot.Providers)
        {
            if (!providers.TryAdd(provider.Module, provider))
            {
                throw new CompileException($"the imports of \"{provider.Module}\" are answered by {providers[provider.Module].TypeName} and by {provider.TypeName}");
            }
        }

        var names = new HashSet<string>(StringComparer.Ordinal) { "__fill" };
        var functionNumbers = new Dictionary<FunctionTarget, int>();
        var imports = new List<ImportSlot>();
        var providerFields = new SortedDictionary<string, (ImportProvider Provider, FieldDef Field, EntityHandle Type, EntityHandle Opened)>(StringComparer.Ordinal);
        foreach (var import in Program.Imports)
        {
            int number = imports.Count;
            var signature = Lower(import.Type);
            var delegateType = DelegateOf(signature)
                ?? throw new CompileException($"the import {import.ImportModule}.{import.ImportName} has a signature that a host cannot bind ({signature.Key})");
            var field = AddStateField($"I{number}", delegateType.Sig);
            ProviderMethod? method = null;
            if (providers.TryGetValue(import.ImportModule, out var provider))
            {
                method = provider.Find(import.ImportName, signature)
                    ?? throw new CompileException(
                        $"{provider.OpenedTypeName} has no public instance method {import.ImportName} of the signature of the import {import.ImportModule}.{import.ImportName} ({signature.Key})");
                if (!providerFields.ContainsKey(provider.Module))
                {
                    var (type, openedType) = ProviderTypes(provider);
                    providerFields[provider.Module] = (provider, AddStateField("imports:" + provider.Module, SigType.Class(openedType)), type, openedType);
                }
            }

            var wrapper = new MethodDef
            {
                Name = UniqueName(names, import.Name, number),
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = MethodSignature(signature),
            };
            _state.Methods.Add(wrapper);
            imports.Add(new ImportSlot(import, signature, delegateType, field, wrapper, provider, method));
            functionNumbers[import] = number;
            description.Imports.Add((import.ImportModule, import.ImportName, TypeId(signature)));
            description.FunctionNames.Add(wrapper.Name);
        }

        foreach (var (unused, provider) in providers)
        {
            if (!providerFields.ContainsKey(unused))
            {
                _logger.LogWarning("The program imports nothing of \"{Module}\", which {Type} is given for", unused, provider.TypeName);
            }
        }

        // ---- The functions ----
        var functions = DefinedFunctions();
        DeclareFunctions(functions, names, firstNumber: imports.Count);
        for (int i = 0; i < functions.Count; i++)
        {
            functionNumbers[functions[i]] = imports.Count + i;
            description.Functions.Add(TypeId(Lower(functions[i].Type)));
            description.FunctionNames.Add(_methods[functions[i].Function].Name);
        }

        // A shared memory's initial content is put there by the first instance that starts, by a function of the
        // program's own as far as its host can tell
        MethodDef? initMemory = null;
        if (Program.SharedMemory)
        {
            var nothing = new FunctionSignature(CilType.Void, []);
            int number = imports.Count + functions.Count;
            initMemory = DeclareFunction(functions.Count, UniqueName(names, InitMemoryName, number), nothing);
            description.Functions.Add(TypeId(nothing));
            description.FunctionNames.Add(initMemory.Name);
            description.Start = number;
        }

        // The table's entries, by the numbers of their functions
        for (int entry = 1; entry < Program.Table.Count; entry++)
        {
            var target = Program.Table[entry] ?? throw new CompileException($"entry {entry} of the function table is empty");
            description.Elements.Add(functionNumbers[target]);
        }

        static MethodDef Fill() => new()
        {
            Name = "__fill",
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(SigType.Void, [SigType.Array(SigType.NativeInt)]),
        };

        var stateFill = Fill();
        _state.Methods.Add(stateFill);
        var fills = new List<MethodDef>();
        foreach (var (type, _) in _classes)
        {
            var fill = Fill();
            type.Methods.Add(fill);
            fills.Add(fill);
        }

        // ---- The exports: by their positions; with the state as an object, methods of it that call them ----
        var exports = new List<(FunctionExport Export, DelegateType? Delegate, MethodDef? Entry)>();
        foreach (var export in Program.FunctionExports)
        {
            if (!exportedNames.Add(export.Name))
            {
                continue;
            }

            var signature = Lower(export.Target.Type);
            MethodDef? entry = null;
            if (HasStateArgument)
            {
                entry = new MethodDef
                {
                    Name = "export:" + export.Name,
                    Attributes = MethodAttributes.Public | MethodAttributes.HideBySig,
                    Signature = HostSignature(signature, hasThis: true),
                };
                _state.Methods.Add(entry);
            }

            description.Exports.Add((export.Name, ExportKind.Function, functionNumbers[export.Target]));
            exports.Add((export, DelegateOf(signature), entry));
        }

        MethodDef? startEntry = null;
        if (initMemory is not null && HasStateArgument)
        {
            startEntry = new MethodDef
            {
                Name = "start:",
                Attributes = MethodAttributes.Public | MethodAttributes.HideBySig,
                Signature = Signature.Method(SigType.Void, [], hasThis: true),
            };
            _state.Methods.Add(startEntry);
        }

        // What says of which program, by which compiler and for which memory the assembly is: set once all is compiled
        var compilation = Literal("__compilation", SigType.String, null);
        var moduleLength = Literal("__moduleLength", SigType.Int32, null);
        var moduleDigests = Literal("__moduleDigests", SigType.String, null);
        _state.Fields.Add(compilation);
        _state.Fields.Add(Literal("__guardedMemory", SigType.Boolean, true));
        _state.Fields.Add(Literal("__splitFunctions", SigType.Boolean, false));
        _state.Fields.Add(Literal("__functionsPerClass", SigType.Int32, Options.FunctionsPerClass));
        if (providerFields.Count > 0)
        {
            _state.Fields.Add(Literal(
                "StaticImports", SigType.String, string.Join(';', providerFields.Select(p => $"{p.Key}={p.Value.Provider.TypeName}"))));
        }

        _state.Fields.Add(moduleLength);
        _state.Fields.Add(moduleDigests);
        _state.Fields.Add(Literal("__moduleCompiler", SigType.String, rulidot.Runtime.CompilerSourceHash));

        // ---- The stubs of imports that a host does not serve: an object of a message and a value, a pair of
        // methods for each type of delegate ----
        var stub = Writer.DefineType(RulidotNamespace, "Stub", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, ObjectType);
        var stubMessage = new FieldDef { Name = "Message", Attributes = FieldAttributes.Public | FieldAttributes.InitOnly, Signature = Signature.Field(SigType.String) };
        var stubValue = new FieldDef { Name = "Value", Attributes = FieldAttributes.Public | FieldAttributes.InitOnly, Signature = Signature.Field(SigType.Int64) };
        stub.Fields.Add(stubMessage);
        stub.Fields.Add(stubValue);
        var stubConstructor = new MethodDef
        {
            Name = ".ctor",
            Attributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            Signature = Signature.Method(SigType.Void, [SigType.String, SigType.Int64], hasThis: true),
        };
        stub.Methods.Add(stubConstructor);
        var stubMethods = new Dictionary<string, (MethodDef Trap, MethodDef Value, FunctionSignature Signature)>(StringComparer.Ordinal);
        foreach (var import in imports)
        {
            if (!stubMethods.ContainsKey(import.Delegate.Key))
            {
                int k = stubMethods.Count;
                MethodDef Method(string name) => new()
                {
                    Name = name + k,
                    Attributes = MethodAttributes.Public | MethodAttributes.HideBySig,
                    Signature = HostSignature(import.Signature, hasThis: true),
                };
                var pair = (Method("trap"), Method("value"), import.Signature);
                stub.Methods.Add(pair.Item1);
                stub.Methods.Add(pair.Item2);
                stubMethods[import.Delegate.Key] = pair;
            }
        }

        // ---- The binding ----
        var binding = Writer.DefineType(RulidotNamespace, "Binding", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, bindingBase);
        var bindingConstructor = new MethodDef
        {
            Name = ".ctor",
            Attributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            Signature = Signature.Method(SigType.Void, [], hasThis: true),
        };
        binding.Methods.Add(bindingConstructor);
        MethodDef Override(string name, SigType returns, params SigType[] parameters)
        {
            var method = new MethodDef
            {
                Name = name,
                Attributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.Final,
                Signature = Signature.Method(returns, parameters, hasThis: true),
            };
            binding.Methods.Add(method);
            return method;
        }

        var u64 = SigType.UInt64;
        var newState = Override("NewState", SigType.Object);
        var setMemory = Override("SetMemory", SigType.Void, SigType.Object, SigType.Pointer(SigType.UInt8), u64, u64, u64, u64, u64, u64);
        var setImport = Override("SetImport", SigType.Boolean, SigType.Object, SigType.Int32, delegateBase);
        var importType = Override("ImportType", SigType.Class(typeType), SigType.Int32);
        var setImportStub = Override("SetImportStub", SigType.Boolean, SigType.Object, SigType.Int32, SigType.String, SigType.Int64, SigType.Boolean);
        var openStaticImports = Override("OpenStaticImports", SigType.Void, SigType.Object, opened);
        var getGlobal = Override("GetGlobal", SigType.Object, SigType.Object, SigType.Int32);
        var setGlobal = Override("SetGlobal", SigType.Void, SigType.Object, SigType.Int32, SigType.Object);
        var fillTable = Override("Fill", SigType.Void, addresses);
        var setTable = Override("SetTable", SigType.Void, SigType.Object, SigType.Class(functionTable), SigType.NativeInt);
        var setPassiveData = Override("SetPassiveData", SigType.Void, SigType.Object, SigType.Array(bytes));
        var start = Override("Start", SigType.Void, SigType.Object);
        var exportOf = Override("Export", delegateBase, SigType.Object, SigType.Int32);
        var clear = Override("Clear", SigType.Void, SigType.Object);

        // ---- The code ----
        Writer.AssignHandles();
        foreach (var import in imports)
        {
            _importTokens[import.Import] = import.Wrapper.Token;
        }

        var (compiled, codeBytes) = CompileBodies();
        int stateToken = MetadataTokens.GetToken(_state.Handle);
        bool isObject = HasStateArgument;

        // The state for a field of it, in a method of the binding (whose first argument it is, as an object)
        void State(ILBuilder il)
        {
            if (isObject)
            {
                il.LoadArgument(1);
                il.EmitToken(ILOpCode.Castclass, stateToken, 1, 1);
            }
        }

        void Store(ILBuilder il, FieldDef field) => il.EmitToken(isObject ? ILOpCode.Stfld : ILOpCode.Stsfld, field.Token, isObject ? 2 : 1, 0);
        void Load(ILBuilder il, FieldDef field) => il.EmitToken(isObject ? ILOpCode.Ldfld : ILOpCode.Ldsfld, field.Token, isObject ? 1 : 0, 1);

        // A field of the state in a method of the program, which has the state as its last argument
        void LoadOwn(ILBuilder il, FieldDef field, int stateArgument)
        {
            if (isObject)
            {
                il.LoadArgument(stateArgument);
            }

            Load(il, field);
        }

        // The wrappers of the imports
        foreach (var import in imports)
        {
            var il = new ILBuilder();
            int count = import.Signature.Parameters.Length, results = import.Signature.Return == CilType.Void ? 0 : 1;
            if (import.Provider is { } provider)
            {
                var (_, field, _, openedType) = providerFields[provider.Module];
                LoadOwn(il, field, count);
                for (int i = 0; i < count; i++)
                {
                    il.LoadArgument(i);
                }

                int target = Writer.GetMemberReference(openedType, import.Import.ImportName, HostSignature(import.Signature, hasThis: true));
                il.EmitToken(import.Method!.IsVirtual && !provider.IsOpenedSealed ? ILOpCode.Callvirt : ILOpCode.Call, target, count + 1, results);
            }
            else
            {
                LoadOwn(il, import.Field, count);
                for (int i = 0; i < count; i++)
                {
                    il.LoadArgument(i);
                }

                il.EmitToken(ILOpCode.Callvirt, import.Delegate.InvokeToken, count + 1, results);
            }

            il.Emit(ILOpCode.Ret);
            import.Wrapper.Body = il.Assemble();
        }

        // The fills: the entry points of the table's functions, at the numbers of the functions
        void EmitFillOf(MethodDef fill, IEnumerable<(FunctionTarget Target, int Token)> filled)
        {
            var il = new ILBuilder();
            foreach (var (target, token) in filled)
            {
                if (target.TableIndex == 0)
                {
                    continue;
                }

                il.LoadArgument(0);
                il.LoadConstant(functionNumbers[target]);
                il.EmitToken(ILOpCode.Ldftn, token, 0, 1);
                il.Emit(ILOpCode.Stelem_i);
            }

            il.Emit(ILOpCode.Ret);
            fill.Body = il.Assemble();
        }

        EmitFillOf(stateFill, imports.Select(i => ((FunctionTarget)i.Import, i.Wrapper.Token)));
        for (int i = 0; i < _classes.Count; i++)
        {
            EmitFillOf(fills[i], _classes[i].Functions.Select(f => ((FunctionTarget)f.Target, f.Method.Token)));
        }

        // The start of a shared memory
        if (initMemory is not null)
        {
            EmitInitMemory(initMemory, passiveData);
        }

        int TokenOf(FunctionTarget target) => target is DefinedFunction defined ? MethodToken(defined) : ImportToken((ImportedFunction)target);

        // The entries of the exports and of the start: the function with the object they are called on
        foreach (var (export, _, entry) in exports)
        {
            if (entry is null)
            {
                continue;
            }

            var signature = Lower(export.Target.Type);
            var il = new ILBuilder();
            for (int i = 1; i <= signature.Parameters.Length; i++)
            {
                il.LoadArgument(i);
            }

            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Call, TokenOf(export.Target), signature.Parameters.Length + 1, signature.Return == CilType.Void ? 0 : 1);
            il.Emit(ILOpCode.Ret);
            entry.Body = il.Assemble();
        }

        if (startEntry is not null)
        {
            var il = new ILBuilder();
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Call, initMemory!.Token, 1, 0);
            il.Emit(ILOpCode.Ret);
            startEntry.Body = il.Assemble();
        }

        if (stateConstructor is not null)
        {
            EmitStateConstructor(stateConstructor);
        }

        // The stubs
        int objectConstructor = Writer.GetMemberReference(ObjectType, ".ctor", Signature.Method(SigType.Void, [], hasThis: true));
        {
            var il = new ILBuilder();
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Call, objectConstructor, 1, 0);
            il.LoadArgument(0);
            il.LoadArgument(1);
            il.EmitToken(ILOpCode.Stfld, stubMessage.Token, 2, 0);
            il.LoadArgument(0);
            il.LoadArgument(2);
            il.EmitToken(ILOpCode.Stfld, stubValue.Token, 2, 0);
            il.Emit(ILOpCode.Ret);
            stubConstructor.Body = il.Assemble();
        }

        int trapConstructor = Writer.GetMemberReference(trapException, ".ctor", Signature.Method(SigType.Void, [SigType.String], hasThis: true));
        foreach (var (trap, value, signature) in stubMethods.Values)
        {
            var il = new ILBuilder();
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Ldfld, stubMessage.Token, 1, 1);
            il.EmitToken(ILOpCode.Newobj, trapConstructor, 1, 1);
            il.Emit(ILOpCode.Throw);
            trap.Body = il.Assemble();

            il = new ILBuilder();
            if (signature.Return != CilType.Void)
            {
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Ldfld, stubValue.Token, 1, 1);
                switch (signature.Return)
                {
                    case CilType.I4:
                        il.Emit(ILOpCode.Conv_i4);
                        break;
                    case CilType.R4:
                        il.Emit(ILOpCode.Conv_r4);
                        break;
                    case CilType.R8:
                        il.Emit(ILOpCode.Conv_r8);
                        break;
                }
            }

            il.Emit(ILOpCode.Ret);
            value.Body = il.Assemble();
        }

        // ---- The binding's methods ----
        {
            var il = new ILBuilder();
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(bindingBase, ".ctor", Signature.Method(SigType.Void, [], hasThis: true)), 1, 0);
            il.Emit(ILOpCode.Ret);
            bindingConstructor.Body = il.Assemble();
        }

        // NewState
        {
            var il = new ILBuilder();
            if (isObject)
            {
                il.EmitToken(ILOpCode.Newobj, stateConstructor!.Token, 0, 1);
            }
            else
            {
                il.Emit(ILOpCode.Ldnull);
            }

            il.Emit(ILOpCode.Ret);
            newState.Body = il.Assemble();
        }

        // SetMemory(state, memory, size, limit1, limit2, limit4, limit8, addressMask)
        {
            var il = new ILBuilder();
            if (CutsAddresses)
            {
                // The host gives a memory within what the description says. One of more is refused here as well:
                // the code would cut its pointers short of the bytes above 4 GiB, and nothing would say so
                var reached = il.DefineLabel();
                il.LoadArgument(3);
                il.LoadConstant(ReachOf32Bits);
                il.Branch(ILOpCode.Ble_un, reached);
                il.EmitToken(ILOpCode.Ldstr, Writer.GetUserString("this program was compiled for a memory of at most 4 GiB (its pointers are taken as 32 bits), and is given more"), 0, 1);
                il.EmitToken(
                    ILOpCode.Newobj,
                    Writer.GetMemberReference(
                        Writer.GetTypeReference(_systemRuntime, "System", "InvalidOperationException"), ".ctor", Signature.Method(SigType.Void, [SigType.String], hasThis: true)),
                    1,
                    1);
                il.Emit(ILOpCode.Throw);
                il.MarkLabel(reached);
            }

            FieldDef[] fields = [MemoryField, MemorySizeField!, .. limits, MaskField];
            for (int i = 0; i < fields.Length; i++)
            {
                State(il);
                il.LoadArgument(2 + i);
                Store(il, fields[i]);
            }

            il.Emit(ILOpCode.Ret);
            setMemory.Body = il.Assemble();
        }

        // A switch on an argument, to a label for each case; the code after it is what no case takes
        static ILLabel[] Switch(ILBuilder il, int argument, int count, ILLabel otherwise)
        {
            var labels = new ILLabel[count];
            for (int i = 0; i < count; i++)
            {
                labels[i] = il.DefineLabel();
            }

            if (count > 0)
            {
                il.LoadArgument(argument);
                il.Switch(labels);
            }

            il.Branch(ILOpCode.Br, otherwise);
            return labels;
        }

        // SetImport(state, import, function): the delegate, where it is of the import's type
        {
            var il = new ILBuilder();
            var no = il.DefineLabel();
            var cases = Switch(il, 2, imports.Count, no);
            for (int i = 0; i < imports.Count; i++)
            {
                il.MarkLabel(cases[i]);
                il.LoadArgument(3);
                il.EmitToken(ILOpCode.Isinst, imports[i].Delegate.TypeToken, 1, 1);
                il.Branch(ILOpCode.Brfalse, no);
                State(il);
                il.LoadArgument(3);
                il.EmitToken(ILOpCode.Castclass, imports[i].Delegate.TypeToken, 1, 1);
                Store(il, imports[i].Field);
                il.LoadConstant(1);
                il.Emit(ILOpCode.Ret);
            }

            il.MarkLabel(no);
            il.LoadConstant(0);
            il.Emit(ILOpCode.Ret);
            setImport.Body = il.Assemble();
        }

        // ImportType(import)
        {
            var runtimeTypeHandle = SigType.ValueType(Writer.GetTypeReference(_systemRuntime, "System", "RuntimeTypeHandle"));
            int typeOf = Writer.GetMemberReference(typeType, "GetTypeFromHandle", Signature.Method(SigType.Class(typeType), [runtimeTypeHandle]));
            var il = new ILBuilder();
            var none = il.DefineLabel();
            var cases = Switch(il, 1, imports.Count, none);
            for (int i = 0; i < imports.Count; i++)
            {
                il.MarkLabel(cases[i]);
                il.EmitToken(ILOpCode.Ldtoken, imports[i].Delegate.TypeToken, 0, 1);
                il.EmitToken(ILOpCode.Call, typeOf, 1, 1);
                il.Emit(ILOpCode.Ret);
            }

            il.MarkLabel(none);
            il.Emit(ILOpCode.Ldnull);
            il.Emit(ILOpCode.Ret);
            importType.Body = il.Assemble();
        }

        // SetImportStub(state, import, message, value, returns): a stub, and the delegate on the one of its methods
        // that traps or the one that returns the value
        {
            var il = new ILBuilder();
            var no = il.DefineLabel();
            var cases = Switch(il, 2, imports.Count, no);
            for (int i = 0; i < imports.Count; i++)
            {
                var (trap, value, _) = stubMethods[imports[i].Delegate.Key];
                var returns = il.DefineLabel();
                var make = il.DefineLabel();
                il.MarkLabel(cases[i]);
                State(il);
                il.LoadArgument(3);
                il.LoadArgument(4);
                il.EmitToken(ILOpCode.Newobj, stubConstructor.Token, 2, 1);
                il.LoadArgument(5);
                il.Branch(ILOpCode.Brtrue, returns);
                il.EmitToken(ILOpCode.Ldftn, trap.Token, 0, 1);
                il.Branch(ILOpCode.Br, make);
                il.MarkLabel(returns);
                il.EmitToken(ILOpCode.Ldftn, value.Token, 0, 1);
                il.MarkLabel(make);
                il.EmitToken(ILOpCode.Newobj, imports[i].Delegate.ConstructorToken, 2, 1);
                Store(il, imports[i].Field);
                il.LoadConstant(1);
                il.Emit(ILOpCode.Ret);
            }

            il.MarkLabel(no);
            il.LoadConstant(0);
            il.Emit(ILOpCode.Ret);
            setImportStub.Body = il.Assemble();
        }

        // OpenStaticImports(state, opened): each provider's object for this instance, into the state and into the
        // dictionary under the module's name
        {
            int setItem = Writer.GetMemberReference(
                Writer.GetTypeSpecification(opened), "set_Item", Signature.Method(SigType.Void, [SigType.TypeParameter(0), SigType.TypeParameter(1)], hasThis: true));
            var il = new ILBuilder();
            foreach (var (answered, (_, field, type, openedType)) in providerFields)
            {
                int open = Writer.GetMemberReference(type, "Open", Signature.Method(SigType.Class(openedType), []));
                State(il);
                il.EmitToken(ILOpCode.Call, open, 0, 1);
                Store(il, field);
                il.LoadArgument(2);
                il.EmitToken(ILOpCode.Ldstr, Writer.GetUserString(answered), 0, 1);
                State(il);
                Load(il, field);
                il.EmitToken(ILOpCode.Callvirt, setItem, 3, 0);
            }

            il.Emit(ILOpCode.Ret);
            openStaticImports.Body = il.Assemble();
        }

        // GetGlobal(state, global), SetGlobal(state, global, value): a value of the global's type in a box
        {
            int outOfRange = Writer.GetMemberReference(
                Writer.GetTypeReference(_systemRuntime, "System", "ArgumentOutOfRangeException"), ".ctor", Signature.Method(SigType.Void, [SigType.String], hasThis: true));
            int BoxOf(CilType type) => MetadataTokens.GetToken(Writer.GetTypeReference(_systemRuntime, "System", type == CilType.I4 ? "Int32" : "Int64"));
            void Outside(ILBuilder il)
            {
                il.EmitToken(ILOpCode.Ldstr, Writer.GetUserString("global"), 0, 1);
                il.EmitToken(ILOpCode.Newobj, outOfRange, 1, 1);
                il.Emit(ILOpCode.Throw);
            }

            var il = new ILBuilder();
            var outside = il.DefineLabel();
            var cases = Switch(il, 2, globals.Count, outside);
            for (int g = 0; g < globals.Count; g++)
            {
                il.MarkLabel(cases[g]);
                State(il);
                Load(il, globals[g].Field);
                il.EmitToken(ILOpCode.Box, BoxOf(globals[g].Type), 1, 1);
                il.Emit(ILOpCode.Ret);
            }

            il.MarkLabel(outside);
            Outside(il);
            getGlobal.Body = il.Assemble();

            il = new ILBuilder();
            outside = il.DefineLabel();
            cases = Switch(il, 2, globals.Count, outside);
            for (int g = 0; g < globals.Count; g++)
            {
                il.MarkLabel(cases[g]);
                State(il);
                il.LoadArgument(3);
                il.EmitToken(ILOpCode.Unbox_any, BoxOf(globals[g].Type), 1, 1);
                Store(il, globals[g].Field);
                il.Emit(ILOpCode.Ret);
            }

            il.MarkLabel(outside);
            Outside(il);
            setGlobal.Body = il.Assemble();
        }

        // Fill(functions): the state class's fill (the imports' wrappers) and every function class's
        {
            var il = new ILBuilder();
            foreach (var fill in fills.Prepend(stateFill))
            {
                il.LoadArgument(1);
                il.EmitToken(ILOpCode.Call, fill.Token, 1, 0);
            }

            il.Emit(ILOpCode.Ret);
            fillTable.Body = il.Assemble();
        }

        // SetTable(state, table, address), SetPassiveData(state, data)
        {
            var il = new ILBuilder();
            State(il);
            il.LoadArgument(2);
            Store(il, FunctionsField);
            State(il);
            il.LoadArgument(3);
            Store(il, TableField!);
            il.Emit(ILOpCode.Ret);
            setTable.Body = il.Assemble();

            il = new ILBuilder();
            State(il);
            il.LoadArgument(2);
            Store(il, passiveData);
            il.Emit(ILOpCode.Ret);
            setPassiveData.Body = il.Assemble();
        }

        // Start(state)
        {
            var il = new ILBuilder();
            if (initMemory is not null)
            {
                State(il);
                il.EmitToken(ILOpCode.Call, initMemory.Token, isObject ? 1 : 0, 0);
            }

            il.Emit(ILOpCode.Ret);
            start.Body = il.Assemble();
        }

        // Export(state, export): a function's delegate, on the function's method, or on the state's method that
        // calls it with the object
        {
            var il = new ILBuilder();
            var notAFunction = il.DefineLabel();
            var cases = Switch(il, 2, description.Exports.Count, notAFunction);
            var byName = exports.ToDictionary(e => e.Export.Name, StringComparer.Ordinal);
            for (int position = 0; position < description.Exports.Count; position++)
            {
                il.MarkLabel(cases[position]);
                var (name, kind, _) = description.Exports[position];
                if (kind != ExportKind.Function || byName[name] is not { Delegate: { } delegateType } export)
                {
                    il.Branch(ILOpCode.Br, notAFunction);
                    continue;
                }

                if (isObject)
                {
                    State(il);
                    il.EmitToken(ILOpCode.Ldftn, export.Entry!.Token, 0, 1);
                }
                else
                {
                    il.Emit(ILOpCode.Ldnull);
                    il.EmitToken(ILOpCode.Ldftn, TokenOf(export.Export.Target), 0, 1);
                }

                il.EmitToken(ILOpCode.Newobj, delegateType.ConstructorToken, 2, 1);
                il.Emit(ILOpCode.Ret);
            }

            il.MarkLabel(notAFunction);
            il.Emit(ILOpCode.Ldnull);
            il.Emit(ILOpCode.Ret);
            exportOf.Body = il.Assemble();
        }

        // Clear(state): every field an instantiation sets, to nothing
        {
            var il = new ILBuilder();
            var done = il.DefineLabel();
            if (isObject)
            {
                il.LoadArgument(1);
                il.Branch(ILOpCode.Brfalse, done);
            }

            void Reset(FieldDef field, Action<ILBuilder> zero)
            {
                State(il);
                zero(il);
                Store(il, field);
            }

            static void Null(ILBuilder il) => il.Emit(ILOpCode.Ldnull);
            static void Zero64(ILBuilder il) => il.LoadConstant(0L);
            static void ZeroNative(ILBuilder il)
            {
                il.LoadConstant(0);
                il.Emit(ILOpCode.Conv_u);
            }

            Reset(MemoryField, ZeroNative);
            Reset(MemorySizeField!, Zero64);
            foreach (var limit in limits)
            {
                Reset(limit, Zero64);
            }

            Reset(MaskField, Zero64);
            Reset(TableField!, ZeroNative);
            Reset(FunctionsField, Null);
            Reset(passiveData, Null);
            foreach (var global in globals)
            {
                if (global.Type == CilType.I4)
                {
                    Reset(global.Field, static il => il.LoadConstant(0));
                }
                else
                {
                    Reset(global.Field, Zero64);
                }
            }

            foreach (var import in imports)
            {
                Reset(import.Field, Null);
            }

            foreach (var (_, field, _, _) in providerFields.Values)
            {
                Reset(field, Null);
            }

            il.MarkLabel(done);
            il.Emit(ILOpCode.Ret);
            clear.Body = il.Assemble();
        }

        // ---- The description, and what the assembly says of itself ----
        description.Types.AddRange(_types);
        foreach (var segment in Program.DataSegments)
        {
            description.Data.Add((segment.Address, segment.Bytes));
        }

        // The code is no part of the description, and is what the assembly is of: a hash of it stands in its place,
        // so that other code is another program for whatever keeps something by the program's identity
        description.CustomSections.Add(new CustomSection("rilica.code", HashOfCode()));
        if (providerFields.Count > 0)
        {
            using var modules = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (_, (provider, _, _, _)) in providerFields)
            {
                modules.AppendData(provider.AssemblyHash);
                if (provider.OpenedAssemblyHash is { } openedAssembly)
                {
                    modules.AppendData(openedAssembly);
                }
            }

            description.CustomSections.Add(new CustomSection("rulidot.modules", modules.GetHashAndReset()));
        }

        description.CustomSections.AddRange(rulidot.CustomSections);
        byte[] module = description.Write();
        var (digests, id) = IdentityOf(module, rulidot.Runtime.CompilerSourceHash);
        compilation.Constant = id;
        moduleLength.Constant = module.Length;
        moduleDigests.Constant = digests;
        Writer.AddResource("Wasm.Module", module);

        WriteAssembly(output);
        _logger.LogInformation(
            "Compiled {Functions} functions to {Bytes} bytes of CIL in {Classes} classes for Rulidot's host ({Imports} imports, {Exports} exports, {Inlined} to inline and {Never} not to, a description of {Description} bytes, compilation {Id}), in {Elapsed} ms",
            compiled, codeBytes, _classes.Count, imports.Count, description.Exports.Count, _inliningSummary.Inlined, _inliningSummary.Never, module.Length, id, timer.ElapsedMilliseconds);
    }

    /// <summary>The signature of a method that takes a function's own parameters and nothing of the program's state.</summary>
    private byte[] HostSignature(FunctionSignature signature, bool hasThis)
    {
        var parameters = new SigType[signature.Parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = Sig(signature.Parameters[i]);
        }

        return Signature.Method(Sig(signature.Return), parameters, hasThis);
    }

    /// <summary>
    /// The delegate type a host calls a function of a signature by, and binds an import of it with: the framework's
    /// <c>Action</c> or <c>Func</c> of the parameters' types. Null for a signature that those do not have.
    /// </summary>
    private DelegateType? DelegateOf(FunctionSignature signature)
    {
        if (_delegateTypes.TryGetValue(signature.Key, out var known))
        {
            return known;
        }

        static bool IsPlain(CilType type) => type is CilType.I4 or CilType.I8 or CilType.R4 or CilType.R8;
        DelegateType? made = null;
        bool returns = signature.Return != CilType.Void;
        if (signature.Parameters.Length <= 16 && signature.Parameters.All(IsPlain) && (!returns || IsPlain(signature.Return)))
        {
            int count = signature.Parameters.Length;
            var constructor = Signature.Method(SigType.Void, [SigType.Object, SigType.NativeInt], hasThis: true);
            if (!returns && count == 0)
            {
                var action = Writer.GetTypeReference(_systemRuntime, "System", "Action");
                made = new DelegateType(
                    SigType.Class(action),
                    MetadataTokens.GetToken(action),
                    Writer.GetMemberReference(action, "Invoke", Signature.Method(SigType.Void, [], hasThis: true)),
                    Writer.GetMemberReference(action, ".ctor", constructor),
                    signature.Key);
            }
            else
            {
                // The arguments of the generic type are the parameters' types, and the result's after them
                var arguments = new List<SigType>(count + 1);
                var parameters = new SigType[count];
                for (int i = 0; i < count; i++)
                {
                    arguments.Add(Sig(signature.Parameters[i]));
                    parameters[i] = SigType.TypeParameter(i);
                }

                if (returns)
                {
                    arguments.Add(Sig(signature.Return));
                }

                var definition = Writer.GetTypeReference(_systemRuntime, "System", returns ? $"Func`{count + 1}" : $"Action`{count}");
                var type = SigType.Generic(definition, [.. arguments]);
                var specification = Writer.GetTypeSpecification(type);
                made = new DelegateType(
                    type,
                    MetadataTokens.GetToken(specification),
                    Writer.GetMemberReference(
                        specification, "Invoke", Signature.Method(returns ? SigType.TypeParameter(count) : SigType.Void, parameters, hasThis: true)),
                    Writer.GetMemberReference(specification, ".ctor", constructor),
                    signature.Key);
            }
        }

        _delegateTypes[signature.Key] = made;
        return made;
    }

    /// <summary>References to a provider's type and to the type of the object it opens.</summary>
    private (EntityHandle Type, EntityHandle Opened) ProviderTypes(ImportProvider provider)
    {
        AssemblyReferenceHandle Assembly(string name, Version version)
        {
            if (!_providerAssemblies.TryGetValue(name, out var assembly))
            {
                _providerAssemblies[name] = assembly = Writer.AddAssemblyReference(name, version);
            }

            return assembly;
        }

        int split = provider.TypeName.LastIndexOf('.');
        var type = Writer.GetTypeReference(
            Assembly(provider.AssemblyName, provider.AssemblyVersion), split < 0 ? "" : provider.TypeName[..split], provider.TypeName[(split + 1)..]);

        // The object's class is of the provider's assembly or of another. A nested type is named within the type it
        // is nested in
        EntityHandle opened = Writer.GetTypeReference(
            Assembly(provider.OpenedAssemblyName, provider.OpenedAssemblyVersion), provider.OpenedNamespace, provider.OpenedNames[0]);
        for (int i = 1; i < provider.OpenedNames.Length; i++)
        {
            opened = Writer.GetTypeReference(opened, "", provider.OpenedNames[i]);
        }

        return (type, opened);
    }

    /// <summary>
    /// The start of a program whose memory several instances run on: the first to start puts the initial memory
    /// there, under the word that the linker placed for it, and the others wait until it is there. As wasm-ld's
    /// <c>__wasm_init_memory</c> does it, whose host this code's host is used to.
    /// </summary>
    private void EmitInitMemory(MethodDef method, FieldDef passiveData)
    {
        if (!Program.TryGetSymbolAddress(Linker.Linker.InitFlagSymbol, out long flag))
        {
            throw new CompileException($"the program's memory is shared, and the link gave it no {Linker.Linker.InitFlagSymbol}");
        }

        var il = new ILBuilder();
        bool isObject = HasStateArgument;
        void LoadState(FieldDef field)
        {
            if (isObject)
            {
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Ldfld, field.Token, 1, 1);
            }
            else
            {
                il.EmitToken(ILOpCode.Ldsfld, field.Token, 0, 1);
            }
        }

        void Address(long address)
        {
            LoadState(MemoryField);
            il.LoadConstant(address);
            il.Emit(ILOpCode.Conv_u);
            il.Emit(ILOpCode.Add);
        }

        var done = il.DefineLabel();
        Address(flag);
        il.EmitToken(ILOpCode.Call, Ops("BeginSharedImage", SigType.Boolean, SigType.NativeInt), 1, 1);
        il.Branch(ILOpCode.Brfalse, done);
        int copy = Ops("CopySegment", SigType.Void, SigType.Array(SigType.UInt8), SigType.NativeInt);
        for (int i = 0; i < Program.DataSegments.Count; i++)
        {
            LoadState(passiveData);
            il.LoadConstant(i);
            il.Emit(ILOpCode.Ldelem_ref);
            Address(Program.DataSegments[i].Address);
            il.EmitToken(ILOpCode.Call, copy, 2, 0);
        }

        Address(flag);
        il.EmitToken(ILOpCode.Call, Ops("EndSharedImage", SigType.Void, SigType.NativeInt), 1, 0);
        il.MarkLabel(done);

        // The segments have been copied or are another instance's to copy: this instance keeps none
        if (isObject)
        {
            il.LoadArgument(0);
            il.Emit(ILOpCode.Ldnull);
            il.EmitToken(ILOpCode.Stfld, passiveData.Token, 2, 0);
        }
        else
        {
            il.Emit(ILOpCode.Ldnull);
            il.EmitToken(ILOpCode.Stsfld, passiveData.Token, 1, 0);
        }

        il.Emit(ILOpCode.Ret);
        method.Body = il.Assemble();
    }

    /// <summary>
    /// A hash of every method's name, signature, code and what it says of how it is compiled (to inline it, or not
    /// to), in the order of the classes.
    /// </summary>
    private byte[] HashOfCode()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"atomics={Options.Atomics};state={Options.StateMode};"));
        foreach (var (type, _) in _classes)
        {
            foreach (var method in type.Methods)
            {
                hash.AppendData(Encoding.UTF8.GetBytes(method.Name));
                hash.AppendData(BitConverter.GetBytes((int)method.ImplAttributes));
                hash.AppendData(method.Signature);
                if (method.Body is { } body)
                {
                    hash.AppendData(body.Code);
                }
            }
        }

        return hash.GetHashAndReset();
    }

    /// <summary>
    /// What Rulidot's host identifies a program and what a compiler made of it by: the SHA-256 of each mebibyte of
    /// the module, and the hash of the compiler's source, the module's length and those digests. The host makes the
    /// same of what the assembly says, and takes the assembly when the two agree.
    /// </summary>
    internal static (string Digests, string CompilationId) IdentityOf(ReadOnlySpan<byte> module, string compilerSourceHash)
    {
        const int Piece = 1 << 20;
        int pieces = (int)(((long)module.Length + Piece - 1) / Piece);
        byte[] digests = new byte[pieces * SHA256.HashSizeInBytes];
        for (int i = 0; i < pieces; i++)
        {
            SHA256.HashData(module.Slice(i * Piece, Math.Min(Piece, module.Length - (i * Piece))), digests.AsSpan(i * SHA256.HashSizeInBytes));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(compilerSourceHash));
        Span<byte> length = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(length, module.Length);
        hash.AppendData(length);
        hash.AppendData(digests);
        return (Convert.ToHexStringLower(digests), Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
