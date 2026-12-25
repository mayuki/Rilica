using Microsoft.Extensions.Logging;
using Rilica.IR;

namespace Rilica.Compiler;

// What a program calls that is known not to work before it is run.
internal sealed partial class ModuleCompiler
{
    /// <summary>The attributes that clang makes of C's <c>warning("...")</c> and <c>error("...")</c>.</summary>
    private const string WarningMark = "dontcall-warn", ErrorMark = "dontcall-error";

    /// <summary>
    /// Tells every call of a function that its header marks as one not to call. LLVM leaves this to the code generator
    /// of a target, which sees what is left after the optimizations; here that is this compiler. The mark is the one
    /// that the module of the call has, not the one of the definition: a library's own calls were compiled without the
    /// header that has the marks.
    /// </summary>
    private void CheckCalls()
    {
        if (Options.UnsupportedCalls == UnsupportedCalls.Ignore)
        {
            return;
        }

        var warned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in DefinedFunctions().Select(static target => target.Function))
        {
            warned.Clear();
            foreach (var call in function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                if (call.Callee is not GlobalValue callee || CalledFunction(callee) is not { Attributes.Count: > 0 } called)
                {
                    continue;
                }

                string? error = called.GetAttribute(ErrorMark);
                if ((error ?? called.GetAttribute(WarningMark)) is not { } message)
                {
                    continue;
                }

                // (the line of the function's own that code inlined into it stands at)
                var location = call.Location?.Outermost;
                if (error is not null || Options.UnsupportedCalls == UnsupportedCalls.Error)
                {
                    Report(function, $"a call of {callee.Name}: {message}", location?.Line ?? 0);
                }
                else if (warned.Add(callee.Name!))
                {
                    string file = function.SourceFile ?? function.Parent.Name;
                    _logger.LogWarning(
                        "{Function} ({Place}) calls {Callee}: {Message}",
                        function.Name, location is { Line: > 0 } ? $"{file}:{location.Line}" : file, callee.Name, message);
                }
            }
        }
    }

    /// <summary>The function a module calls by a name of its own: a function of it, or what an alias of it names.</summary>
    private static Function? CalledFunction(GlobalValue callee)
    {
        // (an alias of an alias ends somewhere in a module that LLVM read)
        while (callee is GlobalAlias { Aliasee: GlobalValue aliasee })
        {
            callee = aliasee;
        }

        return callee as Function;
    }
}
