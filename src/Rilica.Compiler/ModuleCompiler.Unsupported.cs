using Microsoft.Extensions.Logging;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

// What a program calls that is known not to work before it is run.
internal sealed partial class ModuleCompiler
{
    /// <summary>The attributes that clang makes of C's <c>warning("...")</c> and <c>error("...")</c>.</summary>
    private const string WarningMark = "dontcall-warn", ErrorMark = "dontcall-error";

    /// <summary>What a mark begins with that is true only of a program that one thread runs (<c>eng/musl/unsupported.txt</c>).</summary>
    private const string OneThreadOnly = "[one thread] ";

    /// <summary>
    /// Tells every call of a function that its header marks as one not to call, and every call that must be a tail call
    /// and passes a variable that is gone by then. LLVM leaves the first to the code generator of a target, which sees
    /// what is left after the optimizations; here that is this compiler. The mark is the one that the module of the call
    /// has, not the one of the definition: a library's own calls were compiled without the header that has the marks.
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
            bool isToldOfVariable = false;
            foreach (var call in function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                if (call.IsMustTail && !isToldOfVariable && Array.Exists(call.Operands, IsVariableOfTheCaller))
                {
                    isToldOfVariable = true;
                    if (Options.UnsupportedCalls == UnsupportedCalls.Error)
                    {
                        Report(function, "a call that must be a tail call (musttail) and passes the address of a variable of the caller, which is gone by then", LineOf(call));
                    }
                    else
                    {
                        _logger.LogWarning(
                            "{Function} ({Place}) passes the address of a variable of its own to a call that must be a tail call (musttail): the variable is gone when the callee runs",
                            function.Name, PlaceOf(function, call));
                    }
                }

                if (call.Callee is not GlobalValue callee || CalledFunction(callee) is not { Attributes.Count: > 0 } called)
                {
                    continue;
                }

                string? error = called.GetAttribute(ErrorMark);
                if ((error ?? called.GetAttribute(WarningMark)) is not { } message)
                {
                    continue;
                }

                if (message.StartsWith(OneThreadOnly, StringComparison.Ordinal))
                {
                    if (RunsOnSeveralThreads)
                    {
                        continue;
                    }

                    // (the mark's own words say what other programs are to be compiled with, which this one is already)
                    message = IsHosted ? "it cannot work, since a program that an application runs (--hosted) has one thread" : message[OneThreadOnly.Length..];
                }

                if (error is not null || Options.UnsupportedCalls == UnsupportedCalls.Error)
                {
                    Report(function, $"a call of {callee.Name}: {message}", LineOf(call));
                }
                else if (warned.Add(callee.Name!))
                {
                    _logger.LogWarning("{Function} ({Place}) calls {Callee}: {Message}", function.Name, PlaceOf(function, call), callee.Name, message);
                }
            }
        }
    }

    // (the line of the function's own that code inlined into it stands at)
    private static int LineOf(CallInst call) => call.Location?.Outermost.Line ?? 0;

    private static string PlaceOf(Function function, CallInst call)
    {
        string file = function.SourceFile ?? function.Parent.Name;
        return LineOf(call) is > 0 and int line ? $"{file}:{line}" : file;
    }

    /// <summary>Whether a value is the address of a variable in the frame of the function, or of a place in one.</summary>
    private static bool IsVariableOfTheCaller(Value value)
    {
        while (value is GetElementPtrInst place)
        {
            value = place.Operands[0];
        }

        return value is AllocaInst;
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

    /// <summary>What <see cref="CheckImports"/> found, for each import module that has something missing.</summary>
    private readonly List<string> _missingImports = [];

    /// <summary>
    /// Looks for every import that is bound to a type in that type, where its assembly was given
    /// (<see cref="CompilerOptions.References"/>). A binding is a name that the runtime looks up when a method that
    /// calls it is compiled by the JIT: what is not there would be found then, function by function.
    /// </summary>
    private void CheckImports()
    {
        foreach (var imports in Program.Imports.GroupBy(static import => import.ImportModule))
        {
            if (!Options.ImportBindings.TryGetValue(imports.Key, out var binding) || ReferenceTo(binding) is not { } reference)
            {
                continue;
            }

            if (reference.FunctionsOf(binding.TypeName) is not { } functions)
            {
                _missingImports.Add($"{reference.Path} has no public type {binding.TypeName}, to which the module '{imports.Key}' is bound");
                continue;
            }

            var missing = imports.Where(import => !functions.Contains(import.ImportName)).ToList();
            if (missing.Count > 0)
            {
                _missingImports.Add(
                    $"{binding.TypeName} ({binding.AssemblyName}) has no public static method for these imports of the module '{imports.Key}':" +
                    string.Concat(missing.Select(import => $"\n  {import.ImportName} (referenced by {ReferrersOf(import)})")));
            }
        }
    }

    /// <summary>The assembly that has a type of the host's, where the compiler was given it to look into.</summary>
    private ReferenceAssembly? ReferenceTo(ImportBinding binding) =>
        Options.References.Find(reference => reference.Name.Equals(binding.AssemblyName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The modules that call an import or take its address, the first few by name.</summary>
    private string ReferrersOf(ImportedFunction import)
    {
        const int Named = 3;
        var modules = Program.Modules
            .Where(module => module.Functions.Exists(function => function.IsDeclaration && Program.ResolveFunction(function) == import))
            .Select(static module => module.Name)
            .ToList();
        return string.Join(", ", modules.Take(Named)) + (modules.Count > Named ? $" and {modules.Count - Named} more" : "");
    }
}
