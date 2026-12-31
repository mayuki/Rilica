using Rilica.AArch64;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>A function that a library can make known.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Origin">The file that defines it, for a message (<c>libfoo.a(bar.o)</c>).</param>
/// <param name="IsAlias">It is another name of a function.</param>
internal sealed record ExportCandidate(string Name, string Origin, bool IsAlias);

/// <summary>
/// The functions that inputs define for others, which is what a linker makes known of a shared library: not those that
/// are hidden or a file's own, nor those whose name C# cannot write.
/// </summary>
/// <remarks>
/// They are looked for in the files as they are, apart from the link and before it. What a link reads does not tell them:
/// with a link-time optimization the start of the library and all objects are one module, and the members of an archive
/// that has an index are not read at all.
/// </remarks>
/// <param name="Names">The functions, each name once, in the order of the inputs; those of archives of which a link takes what it needs are the last.</param>
/// <param name="LeftOut">How many definitions are none, by the reason.</param>
internal sealed record ExportCandidates(IReadOnlyList<ExportCandidate> Names, IReadOnlyDictionary<string, int> LeftOut)
{
    /// <summary>
    /// The hidden functions that would be candidates otherwise. Hidden is what a shared library does not make known; who links an archive or
    /// an object can call them, so they are public if a header of the library declares them.
    /// </summary>
    public required IReadOnlySet<string> HiddenNames { get; init; }

    public const string Hidden = "hidden", Local = "local to a file", Inline = "inline", Data = "data", MachineCode = "machine code", Unnameable = "with a name that C# cannot write";

    /// <inheritdoc cref="Of(IReadOnlyList{InputSource}, AssemblyOptions)"/>
    public static ExportCandidates Of(IReadOnlyList<InputSource> sources) => Of(sources, new AssemblyOptions(Compiler.Compiler.IsCompiled, HasModuleLevel: true));

    /// <summary>Looks for them.</summary>
    /// <param name="sources">
    /// The inputs whose functions are meant: neither the start of the library nor the C library. All members of an archive
    /// are, whether the link needs them or not.
    /// </param>
    /// <param name="assembly">What becomes of the assembly in modules, as for the link.</param>
    /// <exception cref="ModuleLoadException">A member cannot be read.</exception>
    /// <exception cref="LinkException">A member cannot be read.</exception>
    /// <exception cref="ToolchainException">A member is for another processor or system.</exception>
    public static ExportCandidates Of(IReadOnlyList<InputSource> sources, AssemblyOptions assembly)
    {
        // (an index says neither what is hidden nor what is an alias)
        var inputs = InputFiles.Load([.. sources.Select(static source => source with { Index = null })], machineCode: MachineCodeMode.Lift, assembly: assembly);
        var definitions = new OrderedDictionary<string, Definition>(StringComparer.Ordinal);
        var leftOut = new SortedDictionary<string, int>(StringComparer.Ordinal);

        // One file's declaration hides a function that another defines, as if both said it
        var hidden = inputs
            .SelectMany(static input => input.Modules)
            .SelectMany(static module => module.Functions)
            .Where(static function => function is { IsDeclaration: true, Visibility: Visibility.Hidden })
            .Select(static function => function.Name)
            .ToHashSet(StringComparer.Ordinal);
        var hiddenNames = new HashSet<string>(StringComparer.Ordinal);
        bool IsHidden(GlobalValue value) => value.Visibility == Visibility.Hidden || hidden.Contains(value.Name);
        void LeaveOut(string reason, int count = 1) => leftOut[reason] = leftOut.GetValueOrDefault(reason) + count;

        // What is linked in any case defines a name before every archive, and of these the first that has it
        foreach (var (module, isAlwaysLinked) in inputs
            .Select(static input => (input.Modules, IsAlwaysLinked: input.Source is not { IsArchive: true, WholeArchive: false }))
            .OrderByDescending(static input => input.IsAlwaysLinked)
            .SelectMany(static input => input.Modules.Select(module => (module, input.IsAlwaysLinked))))
        {
            if (module.TargetTriple.Length > 0 && ProgramTargets.Of(module.TargetTriple) != ProgramTarget.AArch64Linux)
            {
                throw new ToolchainException($"{module.Name} is for {module.TargetTriple}: this linker is for {Sysroot.Target}");
            }

            void Define(string name, Definition definition)
            {
                if (!definitions.TryAdd(name, definition) && isAlwaysLinked && definitions[name] is { Candidate: not null } other &&
                    (definition.Candidate is null || (other.IsWeak && !definition.IsWeak)))
                {
                    definitions[name] = definition;
                }
            }

            // What a function of machine code takes is only known from C that calls it: it can be exported by its name
            if ((module.MachineCode ?? module.AssemblyPart?.MachineCode) is MachineCodeObject code)
            {
                foreach (var function in code.Code.Functions.Where(static function => function.Binding != ElfBinding.Local))
                {
                    LeaveOut(MachineCode);
                    Define(function.Name, default);
                }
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

                bool isFunction = IsFunction(value), isInline = value.Linkage is Linkage.LinkOnceAny or Linkage.LinkOnceODR;
                bool isNameable = AssemblyNames.IsName(name);
                if (value.IsLocal || IsHidden(value) || !isFunction || isInline || !isNameable)
                {
                    // (a copy of an inline function gives way to a definition)
                    if (isFunction && !value.IsLocal && !isInline)
                    {
                        Define(name, default);
                        if (IsHidden(value) && isNameable)
                        {
                            hiddenNames.Add(name);
                        }
                    }

                    // (the constants and the variables of a file alone are too many to be told)
                    if (isFunction || !value.IsLocal)
                    {
                        LeaveOut(
                            !isFunction ? Data :
                            value.IsLocal ? Local :
                            IsHidden(value) ? Hidden :
                            isInline ? Inline :
                            Unnameable);
                    }
                }
                else
                {
                    Define(name, new Definition(new ExportCandidate(name, module.Name, value is GlobalAlias), value.IsWeakDefinition));
                }
            }
        }

        return new ExportCandidates([.. definitions.Values.Select(static definition => definition.Candidate).OfType<ExportCandidate>()], leftOut) { HiddenNames = hiddenNames };
    }

    /// <summary>What the link takes for a name: a function for others, or one that is not for them (null).</summary>
    private readonly record struct Definition(ExportCandidate? Candidate, bool IsWeak);

    private static bool IsFunction(Constant value)
    {
        while (value is GlobalAlias alias)
        {
            value = alias.Aliasee;
        }

        return value is Function;
    }
}
