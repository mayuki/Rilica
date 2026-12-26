using System.Reflection;
using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Rilica.Llvm;

/// <summary>Finds libLLVM where the one that comes from NuGet cannot be loaded.</summary>
/// <remarks>
/// That is macOS: the library was built against Homebrew's z3 of its day (4.16), which it names by a path with that
/// version in it, and Homebrew has only a later one. Homebrew's own LLVM of the same version needs no z3.
/// </remarks>
internal static class LlvmLibrary
{
    /// <summary>Homebrew's name for the LLVM of the major version that <c>Directory.Packages.props</c> pins.</summary>
    private const string Formula = "llvm@22";

    /// <summary>Has the binding ask here first. It is to be called before anything of LLVM is.</summary>
    public static void Register()
    {
        if (OperatingSystem.IsMacOS())
        {
            LLVM.ResolveLibrary += Resolve;
        }
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        try
        {
            return NativeLibrary.Load(name, assembly, searchPath);
        }
        catch (DllNotFoundException exception)
        {
            // (where Homebrew is on Arm64, and on x64)
            foreach (string prefix in (string[])["/opt/homebrew", "/usr/local"])
            {
                if (NativeLibrary.TryLoad($"{prefix}/opt/{Formula}/lib/{name}.dylib", out nint library))
                {
                    return library;
                }
            }

            throw new DllNotFoundException(
                $"{name} cannot be loaded. On macOS the one from NuGet needs a library that Homebrew has no more, and Homebrew's LLVM " +
                $"takes its place: `brew install {Formula}`",
                exception);
        }
    }
}
