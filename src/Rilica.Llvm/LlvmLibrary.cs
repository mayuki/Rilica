using System.Reflection;
using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Rilica.Llvm;

/// <summary>Finds libLLVM where the one that comes from NuGet cannot be loaded as it is, or says why it cannot.</summary>
/// <remarks>
/// On macOS the library was built against Homebrew's z3 of its day, which it names by a path with that version in it, and
/// Homebrew keeps only the newest one. Homebrew's own LLVM of the same version goes with the z3 that is there. The tool's package
/// has both beside the program. On x64 Linux, the library needs a libxml2 that many systems do not have yet: see libxml2.c.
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
        else if (OperatingSystem.IsLinux())
        {
            // (the system's loader knows it by its name from here on, whoever asks for it: a real one goes before)
            const string name = "libxml2.so.16";
            string standIn = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(standIn) && !NativeLibrary.TryLoad(name, out _))
            {
                NativeLibrary.TryLoad(standIn, out _);
            }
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

        // (the binding looks for the LLVM of the system first)
        return $"libLLVM cannot be loaded: {reason ?? exception.Message}. It needs glibc 2.38 or later and other libraries; " +
            "on Debian and Ubuntu: apt-get install libz3-4 libedit2 libffi8";
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint dlopen(string path, int flags);

    [LibraryImport("libc")]
    private static partial nint dlerror();

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        // The binding asks for safe directories alone, so Native AOT does not look beside the program. What the system finds by the
        // name alone comes last: under rustup's cargo that is rustc's own LLVM, of whatever version
        string file = $"{name}.dylib";
        foreach (string directory in (string[])[AppContext.BaseDirectory, .. Homebrew.DirectoriesOf(ModuleLoader.LlvmMajorVersion).Select(static directory => $"{directory}/lib")])
        {
            // (where the file is not there, macOS goes on to look for its name as well)
            string path = Path.Combine(directory, file);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out nint library))
            {
                return library;
            }
        }

        try
        {
            return NativeLibrary.Load(name, assembly, searchPath);
        }
        catch (DllNotFoundException exception)
        {
            throw new DllNotFoundException(
                $"{name} cannot be loaded. On macOS the one from NuGet needs a library of Homebrew in one version, and Homebrew's LLVM " +
                $"takes its place: `brew install {Homebrew.FormulaOf(ModuleLoader.LlvmMajorVersion)}`",
                exception);
        }
    }
}
