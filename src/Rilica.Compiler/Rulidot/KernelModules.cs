using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Rilica.Compiler.Rulidot;

/// <summary>A library of C# that is linked into a kernel: an assembly whose methods are hooks, or whose class is a driver.</summary>
public sealed class KernelLibrary
{
    internal KernelLibrary(string file, string name, Version version, byte[] hash)
    {
        File = file;
        Name = name;
        Version = version;
        Hash = hash;
    }

    /// <summary>The file it was read from, for messages.</summary>
    public string File { get; }

    /// <summary>The assembly's name.</summary>
    public string Name { get; }

    public Version Version { get; }

    /// <summary>The SHA-256 of the assembly's file: other code of the library is another kernel for its host.</summary>
    public byte[] Hash { get; }
}

/// <summary>A type of a library, as a reference from another assembly names it.</summary>
/// <param name="Names">The type's name after those of the types it is nested in.</param>
internal sealed record LibraryType(KernelLibrary Library, string Namespace, ImmutableArray<string> Names)
{
    /// <summary>The full name as reflection gives it (<c>Namespace.Outer+Inner</c>), which Rulidot's module linker orders the types by.</summary>
    public string FullName => (Namespace.Length > 0 ? Namespace + "." : "") + string.Join('+', Names);
}

/// <summary>
/// A hook of a library: a public static method <c>int M(Span&lt;byte&gt; output, long monotonicNanoseconds)</c> that
/// runs once when the kernel initializes (<c>[KernelInit]</c>) or is a read-only file of procfs
/// (<c>[ProcFile("name")]</c>).
/// </summary>
public sealed class KernelHook
{
    internal KernelHook(int number, string? fileName, LibraryType type, string methodName)
    {
        Number = number;
        FileName = fileName;
        Type = type;
        MethodName = methodName;
    }

    /// <summary>The number the kernel's side calls it by (<c>rulidot_modules.Invoke</c>).</summary>
    public int Number { get; }

    /// <summary>The file's name at the root of procfs; null for a hook of the kernel's initialization.</summary>
    public string? FileName { get; }

    public bool IsInit => FileName is null;

    /// <summary>The name of the library's assembly.</summary>
    public string Library => Type.Library.Name;

    public string TypeName => Type.FullName;

    public string MethodName { get; }

    internal LibraryType Type { get; }

    public override string ToString() => $"{TypeName}.{MethodName}";
}

/// <summary>The class of a library that is the kernel's input driver in place of the standard one (<c>[KernelInput]</c>).</summary>
public sealed class KernelInputDriver
{
    internal KernelInputDriver(LibraryType type) => Type = type;

    /// <summary>The name of the library's assembly.</summary>
    public string Library => Type.Library.Name;

    public string TypeName => Type.FullName;

    internal LibraryType Type { get; }
}

/// <summary>
/// The libraries of C# that are linked into a kernel for Rulidot's host, as Rulidot's own module linker links them
/// into a WebAssembly kernel (<c>eng/kernel-modules --module</c>): the hooks in the order of their numbers, and the
/// input driver. Of these are made the providers that answer the kernel's imports
/// (<see cref="WriteHooksProvider"/>, <see cref="WriteInputProvider"/>) and the list that the kernel's side is
/// compiled with (<see cref="WriteHookList"/>): the two agree on the numbers because both are made here.
/// </summary>
/// <remarks>
/// The libraries are read, not loaded. The hooks are found as Rulidot's module linker finds them, so that a library
/// has the same files in the same order whichever way its kernel is made: the libraries in the order given, the
/// types by their full names, the methods as they are declared.
/// </remarks>
public sealed partial class KernelModules
{
    /// <summary>The import module that the hooks' provider answers.</summary>
    public const string HooksModule = "rulidot_modules";

    /// <summary>The import module of the input driver.</summary>
    public const string InputModule = "rulidot_input";

    private const int MaxFileName = 255;
    private const string HookShape = "public static int M(Span<byte> output, long monotonicNanoseconds)";

    private readonly KernelModuleApi _api;

    private KernelModules(KernelModuleApi api, IReadOnlyList<KernelLibrary> libraries, IReadOnlyList<KernelHook> hooks, KernelInputDriver? inputDriver)
    {
        _api = api;
        Libraries = libraries;
        Hooks = hooks;
        InputDriver = inputDriver;
    }

    /// <summary>The assembly the libraries are written against.</summary>
    public KernelModuleApi Api => _api;

    public IReadOnlyList<KernelLibrary> Libraries { get; }

    /// <summary>The hooks, each at its number.</summary>
    public IReadOnlyList<KernelHook> Hooks { get; }

    public KernelInputDriver? InputDriver { get; }

    /// <summary>Reads the libraries.</summary>
    /// <param name="api">The assembly the libraries are written against.</param>
    /// <param name="libraries">The libraries' files, each with the name it is called in messages.</param>
    /// <exception cref="CompileException">
    /// A file is no assembly, a hook or a driver is not of the shape it is to have, a file's name is given twice, or
    /// a library has nothing to link.
    /// </exception>
    public static KernelModules Read(KernelModuleApi api, IReadOnlyList<(string Name, byte[] Assembly)> libraries)
    {
        var read = new List<KernelLibrary>();
        var hooks = new List<KernelHook>();
        var files = new Dictionary<string, KernelHook>(StringComparer.Ordinal);
        KernelInputDriver? driver = null;
        foreach (var (file, assembly) in libraries)
        {
            try
            {
                using var pe = new PEReader([.. assembly]);
                var metadata = pe.GetMetadataReader();
                var definition = metadata.GetAssemblyDefinition();
                var library = new KernelLibrary(file, metadata.GetString(definition.Name), definition.Version, SHA256.HashData(assembly));
                if (read.Find(other => string.Equals(other.Name, library.Name, StringComparison.OrdinalIgnoreCase)) is { } same)
                {
                    throw new CompileException($"{file} and {same.File} are the same assembly, {library.Name}: a library is linked once");
                }

                read.Add(library);
                int hooksBefore = hooks.Count;
                var driverBefore = driver;
                new LibraryReader(api, metadata, library, hooks, files).Read(ref driver);
                if (hooks.Count == hooksBefore && ReferenceEquals(driver, driverBefore))
                {
                    throw new CompileException(
                        $"{file} has nothing to link into a kernel: no method with [KernelInit] or [ProcFile], and no class with [KernelInput] (the attributes of {api.AssemblyName})");
                }
            }
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
            {
                throw new CompileException($"{file} is no assembly: {e.Message}");
            }
        }

        return new KernelModules(api, read, hooks, driver);
    }

    /// <summary>Finds the hooks and the driver of one library.</summary>
    private sealed class LibraryReader(KernelModuleApi api, MetadataReader metadata, KernelLibrary library, List<KernelHook> hooks, Dictionary<string, KernelHook> files)
    {
        public void Read(ref KernelInputDriver? driver)
        {
            var types = new List<(TypeDefinitionHandle Handle, LibraryType Type)>();
            foreach (var handle in metadata.TypeDefinitions)
            {
                types.Add((handle, TypeOf(handle)));
            }

            types.Sort(static (a, b) => string.CompareOrdinal(a.Type.FullName, b.Type.FullName));
            foreach (var (handle, type) in types)
            {
                var definition = metadata.GetTypeDefinition(handle);
                if (HasAttribute(definition.GetCustomAttributes(), "KernelInputAttribute", out _))
                {
                    CheckDriver(definition, type);
                    if (driver is not null)
                    {
                        throw new CompileException(
                            $"{driver.TypeName} of {driver.Type.Library.File} and {type.FullName} of {library.File} are both the kernel's input driver ([KernelInput]): a kernel has one");
                    }

                    driver = new KernelInputDriver(type);
                }

                // (a type's methods are in the order of their declarations)
                foreach (var methodHandle in definition.GetMethods())
                {
                    var method = metadata.GetMethodDefinition(methodHandle);
                    bool isFile = HasAttribute(method.GetCustomAttributes(), "ProcFileAttribute", out string? fileName);
                    bool isInit = HasAttribute(method.GetCustomAttributes(), "KernelInitAttribute", out _);
                    if (!isFile && !isInit)
                    {
                        continue;
                    }

                    string where = $"{type.FullName}.{metadata.GetString(method.Name)} of {library.File}";
                    if (isFile && isInit)
                    {
                        throw new CompileException($"{where} has [KernelInit] and [ProcFile]: a method is one hook");
                    }

                    if (!IsVisible(definition) || definition.GetGenericParameters().Count > 0 || !IsHook(method))
                    {
                        throw new CompileException($"{where} is a hook, and is not {HookShape} on a public type that is not generic");
                    }

                    var hook = new KernelHook(hooks.Count, isFile ? CheckFileName(fileName, where) : null, type, metadata.GetString(method.Name));
                    if (hook.FileName is not null && !files.TryAdd(hook.FileName, hook))
                    {
                        var first = files[hook.FileName];
                        throw new CompileException(
                            $"the file \"{hook.FileName}\" of procfs is both {first} of {first.Type.Library.File} and {hook} of {library.File}");
                    }

                    hooks.Add(hook);
                }
            }
        }

        private LibraryType TypeOf(TypeDefinitionHandle handle)
        {
            var names = new List<string>();
            var type = metadata.GetTypeDefinition(handle);
            while (true)
            {
                names.Insert(0, metadata.GetString(type.Name));
                if (type.GetDeclaringType().IsNil)
                {
                    return new LibraryType(library, metadata.GetString(type.Namespace), [.. names]);
                }

                type = metadata.GetTypeDefinition(type.GetDeclaringType());
            }
        }

        /// <summary>Whether a type of the assembly the libraries are written against is what a reference names.</summary>
        private bool IsApiType(EntityHandle handle, string name)
        {
            if (handle.Kind != HandleKind.TypeReference)
            {
                return false;
            }

            var reference = metadata.GetTypeReference((TypeReferenceHandle)handle);
            return metadata.StringComparer.Equals(reference.Name, name) && metadata.StringComparer.Equals(reference.Namespace, KernelModuleApi.Namespace) &&
                reference.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name, api.AssemblyName);
        }

        /// <summary>Whether an attribute of that assembly is among those of a type or a method, and the string it was made with.</summary>
        private bool HasAttribute(CustomAttributeHandleCollection attributes, string name, out string? argument)
        {
            argument = null;
            foreach (var handle in attributes)
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference ||
                    !IsApiType(metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent, name))
                {
                    continue;
                }

                // A prolog of two bytes, then the constructor's arguments: [ProcFile] has one string
                var value = metadata.GetBlobReader(attribute.Value);
                if (name == "ProcFileAttribute" && value.Length >= 4 && value.ReadUInt16() == 1)
                {
                    argument = value.ReadSerializedString();
                }

                return true;
            }

            return false;
        }

        /// <summary>Whether a type is one that code outside its assembly can name: public, and nested in such types only.</summary>
        private bool IsVisible(TypeDefinition type)
        {
            while (true)
            {
                var visibility = type.Attributes & TypeAttributes.VisibilityMask;
                if (type.GetDeclaringType().IsNil)
                {
                    return visibility == TypeAttributes.Public;
                }

                if (visibility != TypeAttributes.NestedPublic)
                {
                    return false;
                }

                type = metadata.GetTypeDefinition(type.GetDeclaringType());
            }
        }

        /// <summary><c>public static int M(Span&lt;byte&gt;, long)</c>, and nothing generic.</summary>
        private bool IsHook(MethodDefinition method)
        {
            const MethodAttributes Mask = MethodAttributes.MemberAccessMask | MethodAttributes.Static | MethodAttributes.Abstract;
            if ((method.Attributes & Mask) != (MethodAttributes.Public | MethodAttributes.Static))
            {
                return false;
            }

            const int ValueType = 0x11, GenericInstance = 0x15;
            var signature = metadata.GetBlobReader(method.Signature);
            var header = signature.ReadSignatureHeader();
            if (header.IsGeneric || header.IsInstance || signature.ReadCompressedInteger() != 2 ||
                signature.ReadSignatureTypeCode() != SignatureTypeCode.Int32 ||
                signature.ReadCompressedInteger() != GenericInstance || signature.ReadCompressedInteger() != ValueType)
            {
                return false;
            }

            var span = signature.ReadTypeHandle();
            return IsNamed(span, "System", "Span`1") && signature.ReadCompressedInteger() == 1 &&
                signature.ReadSignatureTypeCode() == SignatureTypeCode.Byte && signature.ReadSignatureTypeCode() == SignatureTypeCode.Int64;
        }

        private bool IsNamed(EntityHandle handle, string @namespace, string name)
        {
            if (handle.Kind != HandleKind.TypeReference)
            {
                return false;
            }

            var reference = metadata.GetTypeReference((TypeReferenceHandle)handle);
            return metadata.StringComparer.Equals(reference.Name, name) && metadata.StringComparer.Equals(reference.Namespace, @namespace);
        }

        /// <summary>
        /// A name that procfs takes for a file at its root and that needs nothing escaped where it is written into C:
        /// letters, digits, dots, underscores and hyphens of ASCII; not a number (those are the processes), not a
        /// directory's own names.
        /// </summary>
        private static string CheckFileName(string? name, string where)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxFileName || name is "." or ".." || name.All(char.IsAsciiDigit) ||
                name.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            {
                throw new CompileException(
                    $"{where} is the file \"{name}\" of procfs, which is no name for one: 1 to {MaxFileName} letters, digits, '.', '_' and '-' of ASCII, not a number, and not \".\" or \"..\"");
            }

            return name;
        }

        /// <summary>A public class that is not abstract or generic, has a public constructor without parameters and is an <c>IInputDriver</c>.</summary>
        private void CheckDriver(TypeDefinition type, LibraryType named)
        {
            bool isClass = (type.Attributes & TypeAttributes.Interface) == 0 && !IsNamed(type.BaseType, "System", "ValueType") && !IsNamed(type.BaseType, "System", "Enum");
            bool isMade = false;
            foreach (var handle in type.GetMethods())
            {
                var method = metadata.GetMethodDefinition(handle);
                if (metadata.StringComparer.Equals(method.Name, ".ctor") && (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public)
                {
                    var signature = metadata.GetBlobReader(method.Signature);
                    signature.ReadSignatureHeader();
                    isMade |= signature.ReadCompressedInteger() == 0;
                }
            }

            if (!IsVisible(type) || !isClass || (type.Attributes & TypeAttributes.Abstract) != 0 || type.GetGenericParameters().Count > 0 || !isMade || !IsDriver(type))
            {
                throw new CompileException(
                    $"{named.FullName} of {library.File} is the kernel's input driver ([KernelInput]), and is not a public class that implements IInputDriver (itself, or a class of the same library that it derives from), is not abstract or generic and has a public constructor without parameters");
            }
        }

        /// <summary>Whether a class, or one of this assembly that it derives from, implements the driver's interface.</summary>
        private bool IsDriver(TypeDefinition type)
        {
            for (int depth = 0; depth < 64; depth++)
            {
                foreach (var handle in type.GetInterfaceImplementations())
                {
                    if (IsApiType(metadata.GetInterfaceImplementation(handle).Interface, "IInputDriver"))
                    {
                        return true;
                    }
                }

                if (type.BaseType.Kind != HandleKind.TypeDefinition)
                {
                    break;
                }

                type = metadata.GetTypeDefinition((TypeDefinitionHandle)type.BaseType);
            }

            return false;
        }
    }
}
