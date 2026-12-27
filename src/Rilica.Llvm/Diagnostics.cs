using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Rilica.Llvm;

/// <summary>
/// The errors that LLVM tells of what is done in a context. Without a handler of its own, LLVM prints an error and ends the
/// process.
/// </summary>
internal sealed unsafe class Diagnostics : IDisposable
{
    private readonly List<string> _errors = [];
    private GCHandle _handle;

    /// <summary>Listens to a context, which is to be disposed of before this is.</summary>
    public Diagnostics(LLVMContextRef context)
    {
        _handle = GCHandle.Alloc(_errors);
        LLVM.ContextSetDiagnosticHandler(context, &OnDiagnostic, (void*)GCHandle.ToIntPtr(_handle));
    }

    /// <summary>Forgets what was told, and gives it back.</summary>
    public string[] Take()
    {
        string[] errors = [.. _errors];
        _errors.Clear();
        return errors;
    }

    public void Dispose() => _handle.Free();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDiagnostic(LLVMOpaqueDiagnosticInfo* diagnostic, void* context)
    {
        // (warnings and remarks are of no consequence here: what goes on is right)
        if (LLVM.GetDiagInfoSeverity(diagnostic) != LLVMDiagnosticSeverity.LLVMDSError)
        {
            return;
        }

        sbyte* description = LLVM.GetDiagInfoDescription(diagnostic);
        var errors = (List<string>)GCHandle.FromIntPtr((nint)context).Target!;
        errors.Add(Marshal.PtrToStringUTF8((nint)description) ?? "");
        LLVM.DisposeMessage(description);
    }
}
