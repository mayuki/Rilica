using System.Reflection;
using System.Reflection.Metadata;
using System.Text;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler.Rulidot;

/// <summary>
/// What is made of the libraries: the providers, which are assemblies of one type each, and the list of the hooks
/// for the C of the kernel's side.
/// </summary>
/// <remarks>
/// A provider is what Rulidot's module linker generates for the same libraries (its <c>ModuleCatalog</c>), under
/// the same names: a static class whose <c>Open()</c> gives the object that answers the imports for an instance of
/// the kernel, with <c>IsSupported</c> and <c>Unsupported</c> for the host to ask before it loads a kernel. Here it
/// also names itself in its metadata, as the assemblies of the kernel's other parts do, so that
/// <c>rilica compile --provider</c> takes it like those; and it carries the hashes of the libraries, so that a
/// kernel of other libraries is another kernel for its host (<see cref="ImportProvider.AssemblyHash"/>).
/// </remarks>
public sealed partial class KernelModules
{
    /// <summary>The name of the assembly of the hooks' provider.</summary>
    public const string HooksAssemblyName = "Rulidot.Kernel.Hooks";

    /// <summary>The name of the assembly of the provider of a library's input driver.</summary>
    public const string InputAssemblyName = "Rulidot.Kernel.InputFactory";

    private const string GeneratedNamespace = "Rulidot.Kernel.Generated";

    /// <summary>
    /// The assembly of the provider of <see cref="HooksModule"/>: its <c>Open()</c> makes a <c>ModuleImports</c> of
    /// the files' names and of a delegate on each hook, by their numbers. Null when the libraries have no hook.
    /// </summary>
    public byte[]? WriteHooksProvider()
    {
        if (Hooks.Count == 0)
        {
            return null;
        }

        var provider = new ProviderWriter(this, HooksAssemblyName, "Hooks", HooksModule);
        var imports = provider.Api(KernelModuleApi.Namespace, "ModuleImports");
        var callback = provider.Api(KernelModuleApi.Namespace, "KernelCallback");
        var writer = provider.Writer;
        var span = SigType.GenericValueType(writer.GetTypeReference(provider.Framework, "System", "Span`1"), SigType.UInt8);
        byte[] hookSignature = Signature.Method(SigType.Int32, [span, SigType.Int64]);
        int newCallback = writer.GetMemberReference(callback, ".ctor", Signature.Method(SigType.Void, [SigType.Object, SigType.NativeInt], hasThis: true));
        int newImports = writer.GetMemberReference(
            imports, ".ctor", Signature.Method(SigType.Void, [SigType.Array(SigType.String), SigType.Array(SigType.Class(callback))], hasThis: true));
        return provider.Write(SigType.Class(imports), il =>
        {
            // The names: a file's at its hook's number, and nothing at the number of a hook of the initialization
            il.LoadConstant(Hooks.Count);
            il.EmitToken(ILOpCode.Newarr, provider.Token(writer.GetTypeReference(provider.Framework, "System", "String")), 1, 1);
            foreach (var hook in Hooks)
            {
                if (hook.FileName is not null)
                {
                    il.Emit(ILOpCode.Dup);
                    il.LoadConstant(hook.Number);
                    il.EmitToken(ILOpCode.Ldstr, writer.GetUserString(hook.FileName), 0, 1);
                    il.Emit(ILOpCode.Stelem_ref);
                }
            }

            // The hooks: a delegate on each library's method
            il.LoadConstant(Hooks.Count);
            il.EmitToken(ILOpCode.Newarr, provider.Token(callback), 1, 1);
            foreach (var hook in Hooks)
            {
                il.Emit(ILOpCode.Dup);
                il.LoadConstant(hook.Number);
                il.Emit(ILOpCode.Ldnull);
                il.EmitToken(ILOpCode.Ldftn, writer.GetMemberReference(provider.Library(hook.Type), hook.MethodName, hookSignature), 0, 1);
                il.EmitToken(ILOpCode.Newobj, newCallback, 2, 1);
                il.Emit(ILOpCode.Stelem_ref);
            }

            il.EmitToken(ILOpCode.Newobj, newImports, 2, 1);
        });
    }

    /// <summary>
    /// The assembly of the provider that takes the place of the standard one of <see cref="InputModule"/>: its
    /// <c>Open()</c> makes an <c>InputImports</c> of a new driver of the library's class. Null when no library has
    /// a driver.
    /// </summary>
    /// <exception cref="CompileException">The assembly the libraries are written against has nothing to give a driver to.</exception>
    public byte[]? WriteInputProvider()
    {
        if (InputDriver is not { } driver)
        {
            return null;
        }

        if (!_api.HasInputImports)
        {
            throw new CompileException(
                $"{driver.TypeName} of {driver.Type.Library.File} is an input driver, and {_api.AssemblyName} has no {KernelModuleApi.InputNamespace}.InputImports to give one to");
        }

        var provider = new ProviderWriter(this, InputAssemblyName, "InputFactory", InputModule) { SourceHash = _api.InputSourceHash };
        var imports = provider.Api(KernelModuleApi.InputNamespace, "InputImports");
        var driverInterface = provider.Api(KernelModuleApi.Namespace, "IInputDriver");
        var writer = provider.Writer;
        int newDriver = writer.GetMemberReference(provider.Library(driver.Type), ".ctor", Signature.Method(SigType.Void, [], hasThis: true));
        int newImports = writer.GetMemberReference(imports, ".ctor", Signature.Method(SigType.Void, [SigType.Class(driverInterface)], hasThis: true));
        return provider.Write(SigType.Class(imports), il =>
        {
            il.EmitToken(ILOpCode.Newobj, newDriver, 0, 1);
            il.EmitToken(ILOpCode.Newobj, newImports, 1, 1);
        });
    }

    /// <summary>
    /// The hooks for the C of the kernel's side (<c>eng/kernel/rulidot/hooks.c</c>), which is compiled after this
    /// text: the size of a hook's buffer, and a macro that names every hook with its number, a file with its name.
    /// Null when the libraries have no hook.
    /// </summary>
    public string? WriteHookList()
    {
        if (Hooks.Count == 0)
        {
            return null;
        }

        // (what a comment of C or a line of a macro would end at is no part of a name that is written into one)
        static string Comment(string name) => string.Concat(name.Select(static c => c is < ' ' or '\\' or '*' ? '?' : c));

        var text = new StringBuilder();
        text.Append("/* Made by `rilica modules` of ").AppendJoin(", ", Libraries.Select(static library => Comment(library.Name))).Append(".\n");
        text.Append(" * The hooks by the numbers that rulidot_modules.Invoke takes: hooks.c, which follows, is compiled with them. */\n");
        text.Append("#define RULIDOT_HOOK_CAPACITY ").Append(_api.HookCapacity).Append('\n');
        text.Append("#define RULIDOT_HOOKS(INIT, FILE)");
        foreach (var hook in Hooks)
        {
            // (a file's name has only what a string of C takes as it is: CheckFileName)
            text.Append(" \\\n\t");
            text.Append(hook.FileName is null ? $"INIT({hook.Number})" : $"FILE({hook.Number}, \"{hook.FileName}\")");
            text.Append(" /* ").Append(Comment(hook.TypeName)).Append('.').Append(Comment(hook.MethodName)).Append(" */");
        }

        text.Append('\n');
        return text.ToString();
    }

    /// <summary>Writes the assembly of one provider: a static class with <c>Open()</c> and what the host asks it.</summary>
    private sealed class ProviderWriter
    {
        private readonly KernelModules _modules;
        private readonly string _typeName;
        private readonly string _module;
        private readonly AssemblyReferenceHandle _api;
        private readonly Dictionary<KernelLibrary, AssemblyReferenceHandle> _libraries = [];

        public ProviderWriter(KernelModules modules, string assemblyName, string typeName, string module)
        {
            _modules = modules;
            _typeName = typeName;
            _module = module;
            Writer = new AssemblyWriter(assemblyName, new Version(0, 0, 0, 0));
            Framework = Writer.AddAssemblyReference("System.Runtime", new Version(10, 0, 0, 0), [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a]);
            _api = Writer.AddAssemblyReference(modules._api.AssemblyName, modules._api.AssemblyVersion);
        }

        public AssemblyWriter Writer { get; }

        public AssemblyReferenceHandle Framework { get; }

        /// <summary>What the provider says its sources are, where the host compares that with another's.</summary>
        public string? SourceHash { get; init; }

        public TypeReferenceHandle Api(string @namespace, string name) => Writer.GetTypeReference(_api, @namespace, name);

        public int Token(EntityHandle handle) => System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle);

        /// <summary>A reference to a type of a library: a nested type is named within the type it is nested in.</summary>
        public EntityHandle Library(LibraryType type)
        {
            if (!_libraries.TryGetValue(type.Library, out var assembly))
            {
                _libraries[type.Library] = assembly = Writer.AddAssemblyReference(type.Library.Name, type.Library.Version);
            }

            EntityHandle reference = Writer.GetTypeReference(assembly, type.Namespace, type.Names[0]);
            for (int i = 1; i < type.Names.Length; i++)
            {
                reference = Writer.GetTypeReference(reference, "", type.Names[i]);
            }

            return reference;
        }

        /// <param name="opened">The type of the object that answers the imports.</param>
        /// <param name="open">Emits the code that leaves a new such object on the stack.</param>
        public byte[] Write(SigType opened, Action<ILBuilder> open)
        {
            const MethodAttributes Static = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;
            const FieldAttributes Literal = FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault;
            var type = Writer.DefineType(
                GeneratedNamespace,
                _typeName,
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                Writer.GetTypeReference(Framework, "System", "Object"));
            if (SourceHash is not null)
            {
                type.Fields.Add(new FieldDef { Name = "SourceHash", Attributes = Literal, Signature = Signature.Field(SigType.String), Constant = SourceHash });
            }

            // What the provider is made of: with other libraries it is another file, and its kernel another kernel
            type.Fields.Add(new FieldDef
            {
                Name = "Libraries",
                Attributes = Literal,
                Signature = Signature.Field(SigType.String),
                Constant = string.Join(';', _modules.Libraries.Select(static library => $"{library.Name}={Convert.ToHexStringLower(library.Hash)}")),
            });

            MethodDef Getter(string name, SigType returns)
            {
                var getter = new MethodDef { Name = "get_" + name, Attributes = Static | MethodAttributes.SpecialName, Signature = Signature.Method(returns, []) };
                type.Methods.Add(getter);
                type.Properties.Add(new PropertyDef { Name = name, Signature = Signature.Property(returns), Getter = getter });
                return getter;
            }

            var isSupported = Getter("IsSupported", SigType.Boolean);
            var unsupported = Getter("Unsupported", SigType.String);
            var openMethod = new MethodDef { Name = "Open", Attributes = Static, Signature = Signature.Method(opened, []) };
            type.Methods.Add(openMethod);
            Writer.AddAssemblyMetadata(Framework, ImportProvider.MetadataKey, $"{_module}={GeneratedNamespace}.{_typeName}");
            Writer.AssignHandles();

            // The libraries run wherever the kernel's assembly does: there is nothing to say why not
            var il = new ILBuilder();
            il.LoadConstant(1);
            il.Emit(ILOpCode.Ret);
            isSupported.Body = il.Assemble();

            il = new ILBuilder();
            il.EmitToken(ILOpCode.Ldstr, Writer.GetUserString(""), 0, 1);
            il.Emit(ILOpCode.Ret);
            unsupported.Body = il.Assemble();

            il = new ILBuilder();
            open(il);
            il.Emit(ILOpCode.Ret);
            openMethod.Body = il.Assemble();

            using var stream = new MemoryStream();
            Writer.Write(stream);
            return stream.ToArray();
        }
    }
}
