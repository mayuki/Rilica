using System.Reflection;
using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Rilica.Llvm;

/// <summary>Finds libLLVM where the one that comes from NuGet cannot be loaded, or says why it cannot.</summary>
/// <remarks>
/// It is found on macOS: the library was built against Homebrew's z3 of its day (4.16), which it names by a path with that
/// version in it, and Homebrew has only a later one. Homebrew's own LLVM of the same version needs no z3. The tool's package has
/// that one beside the program.
/// </remarks>
internal static partial class LlvmLibrary
{
    /// <summary>Has the binding ask here first. It is to be called before anything of LLVM is.</summary>
    public static void Register()
    {
        if (OperatingSystem.IsMacOS())
        {
            LLVM.ResolveLibrary += Resolve;
        }
    }

    /// <summary>Makes a context, which is the first thing that is asked of LLVM.</summary>
    /// <exception cref="ModuleLoadException">libLLVM cannot be loaded.</exception>
    public static LLVMContextRef CreateContext()
    {
        try
        {
            return LLVMContextRef.Create();
        }
        catch (DllNotFoundException exception)
        {
            throw new ModuleLoadException(OperatingSystem.IsLinux() ? ReasonOnLinux(exception) : exception.Message);
        }
    }

    /// <summary>What the loader of Linux has to say of the libLLVM beside the program, which .NET does not pass on.</summary>
    private static string ReasonOnLinux(DllNotFoundException exception)
    {
        const int now = 2; // RTLD_NOW
        string path = Path.Combine(AppContext.BaseDirectory, "libLLVM.so");
        _ = dlerror(); // (the runtime looks the function up at its first call, which would take the place of the error)
        string? reason = File.Exists(path) && dlopen(path, now) == 0 ? Marshal.PtrToStringUTF8(dlerror()) : null;

        // (the binding looks for the LLVM of the system first. It is the only one where libxml2 is a later one, libxml2.so.16)
        return $"libLLVM cannot be loaded: {reason ?? exception.Message}. It needs glibc 2.38 or later and other libraries; " +
            $"on Debian and Ubuntu: apt-get install libz3-4 libxml2 libedit2, or libllvm{ModuleLoader.LlvmMajorVersion} where the system has it";
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint dlopen(string path, int flags);

    [LibraryImport("libc")]
    private static partial nint dlerror();

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        // (the binding asks for safe directories alone, so Native AOT does not look beside the program)
        if (NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, $"{name}.dylib"), out nint own))
        {
            return own;
        }

        try
        {
            return NativeLibrary.Load(name, assembly, searchPath);
        }
        catch (DllNotFoundException exception)
        {
            foreach (string directory in Homebrew.DirectoriesOf(ModuleLoader.LlvmMajorVersion))
            {
                if (NativeLibrary.TryLoad($"{directory}/lib/{name}.dylib", out nint library))
                {
                    return library;
                }
            }

            throw new DllNotFoundException(
                $"{name} cannot be loaded. On macOS the one from NuGet needs a library that Homebrew has no more, and Homebrew's LLVM " +
                $"takes its place: `brew install {Homebrew.FormulaOf(ModuleLoader.LlvmMajorVersion)}`",
                exception);
        }
    }
}
