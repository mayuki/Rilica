using Rilica.AArch64;
using Rilica.IR;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>A function that a library can make known.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Origin">The file that defines it, for a message (<c>libfoo.a(bar.o)</c>).</param>
/// <param name="IsAlias">It is another name of a function.</param>
internal sealed record ExportCandidate(string Name, string Origin, bool IsAlias);

/// <summary>
/// The functions that inputs define for others, which is what a linker makes known of a shared library: not those that
/// are hidden or a file's own.
/// </summary>
/// <remarks>
/// They are looked for in the files as they are, apart from the link and before it. What a link reads does not tell them:
/// with a link-time optimization the start of the library and all objects are one module, and the members of an archive
/// that has an index are not read at all.
/// </remarks>
/// <param name="Names">The functions in the order of the inputs, each name once.</param>
/// <param name="LeftOut">How many definitions are none, by the reason.</param>
internal sealed record ExportCandidates(IReadOnlyList<ExportCandidate> Names, IReadOnlyDictionary<string, int> LeftOut)
{
    public const string Hidden = "hidden", Local = "local to a file", Inline = "inline", Data = "data", MachineCode = "machine code";

    /// <inheritdoc cref="Of(IReadOnlyList{InputSource}, AssemblyOptions)"/>
    public static ExportCandidates Of(IReadOnlyList<InputSource> sources) => Of(sources, new AssemblyOptions(Compiler.Compiler.IsCompiled, HasModuleLevel: true));

    /// <summary>Looks for them.</summary>
    /// <param name="sources">
    /// The inputs whose functions are meant: neither the start of the library nor the C library. All members of an archive
    /// are, whether the link needs them or not.
    /// </param>
    /// <param name="assembly">What becomes of the assembly in modules, as for the link.</param>
    /// <exception cref="ModuleLoadException">A member cannot be read.</exception>
    /// <exception cref="Linker.LinkException">A member cannot be read.</exception>
    public static ExportCandidates Of(IReadOnlyList<InputSource> sources, AssemblyOptions assembly)
    {
        // (an index says neither what is hidden nor what is an alias)
        var inputs = InputFiles.Load([.. sources.Select(static source => source with { Index = null })], machineCode: MachineCodeMode.Lift, assembly: assembly);
        var names = new List<ExportCandidate>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var leftOut = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void LeaveOut(string reason, int count = 1) => leftOut[reason] = leftOut.GetValueOrDefault(reason) + count;

        foreach (var module in inputs.SelectMany(static input => input.Modules))
        {
            // What a function of machine code takes is only known from C that calls it: it can be exported by its name
            if ((module.MachineCode ?? module.AssemblyPart?.MachineCode) is MachineCodeObject code &&
                code.Code.Functions.Count(static function => function.Binding != ElfBinding.Local) is > 0 and var count)
            {
                LeaveOut(MachineCode, count);
            }

            if (module.MachineCode is not null)
            {
                continue;
            }

            foreach (var value in module.Functions.Concat<GlobalValue>(module.Aliases).Concat(module.Globals))
            {
                if (value.Name is not { Length: > 0 } name || name.StartsWith("llvm.", StringComparison.Ordinal) ||
                    value.IsDeclaration || value.Linkage == Linkage.AvailableExternally)
                {
                    continue;
                }

                bool isFunction = IsFunction(value);
                if (value.IsLocal || value.Visibility == Visibility.Hidden || !isFunction ||
                    value.Linkage is Linkage.LinkOnceAny or Linkage.LinkOnceODR)
                {
                    // (the constants and the variables of a file alone are too many to be told)
                    if (isFunction || !value.IsLocal)
                    {
                        LeaveOut(
                            !isFunction ? Data :
                            value.IsLocal ? Local :
                            value.Visibility == Visibility.Hidden ? Hidden :
                            Inline);
                    }
                }
                else if (known.Add(name))
                {
                    names.Add(new ExportCandidate(name, module.Name, value is GlobalAlias));
                }
            }
        }

        return new ExportCandidates(names, leftOut);
    }

    private static bool IsFunction(Constant value)
    {
        while (value is GlobalAlias alias)
        {
            value = alias.Aliasee;
        }

        return value is Function;
    }
}
