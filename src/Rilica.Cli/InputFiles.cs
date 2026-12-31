using Rilica.AArch64;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Wasm;

namespace Rilica.Cli;

/// <summary>A file of an input: its name for messages, and its content.</summary>
internal sealed record InputMember(string Name, ReadOnlyMemory<byte> Data);

/// <summary>
/// An input of a link: one object (which has several members if it was made of others, <see cref="JoinedObjects"/>), or the
/// members of an archive, of which a link takes all (<see cref="WholeArchive"/>) or those it needs.
/// </summary>
internal sealed record InputSource(string Path, bool IsArchive, bool WholeArchive, List<InputMember> Members)
{
    // A thin archive does not contain the data of its members, so hashing it cannot validate an index.
    public ReadOnlyMemory<byte> ArchiveData { get; init; }
    public ArchiveIndex? Index { get; init; }

    /// <summary>Reads a file of the command line: an object, or an archive with its members.</summary>
    public static InputSource Read(string path, bool wholeArchive)
    {
        byte[] data = File.ReadAllBytes(path);
        if (JoinedObjects.IsOne(data))
        {
            return new InputSource(path, IsArchive: false, WholeArchive: true, JoinedObjects.Read(data, path));
        }

        if (Archive.IsArchive(data))
        {
            var members = Archive.Read(data, path).Select(member => new InputMember($"{path}({member.Name})", member.Data)).ToList();
            if (members.Find(static member => JoinedObjects.IsOne(member.Data.Span)) is { } joined)
            {
                // (a link would take each of its objects by itself, and leave those out that nothing refers to)
                throw new LinkException($"{joined.Name} is an object that `rilica ld.lld -r` made of others, which cannot be in an archive: give it to the link by itself, or put the objects it was made of into the archive");
            }

            return new InputSource(path, IsArchive: true, wholeArchive, members)
            {
                ArchiveData = data.AsSpan().StartsWith("!<arch>\n"u8) ? data : default,
            };
        }

        return new InputSource(path, IsArchive: false, WholeArchive: true, [new InputMember(path, data)]);
    }
}

/// <summary>An input with its members read into modules, and those that none is made of.</summary>
internal sealed record LoadedInput(InputSource Source, List<Module> Modules, List<LeftOutMember> LeftOut);

/// <summary>Reads the members of inputs: bitcode, IR as text, and the objects an assembler makes.</summary>
internal static class InputFiles
{
    /// <summary>
    /// What the program of the inputs is for: the first of its modules tells. (That all are for the same is the linker's to
    /// say, which also refuses what is not supported.)
    /// </summary>
    public static ProgramTarget TargetOf(IEnumerable<LoadedInput> inputs)
    {
        string? triple = FirstTriple(inputs.Select(static input => (input.Source,
            input.Modules.FirstOrDefault(static m => m.TargetTriple.Length > 0)?.TargetTriple)));
        return triple is null ? ProgramTarget.Wasm : ProgramTargets.Of(triple) ?? ProgramTarget.Wasm;
    }

    // Before machine code is loaded and again when choosing the startup, prefer mandatory inputs.
    // An archive still supplies a fallback target even when no member has been selected yet.
    private static string? FirstTriple(IEnumerable<(InputSource Source, string? Triple)> inputs)
    {
        string? fallback = null;
        foreach (var (source, triple) in inputs)
        {
            if (source is { IsArchive: true, WholeArchive: false })
            {
                fallback ??= source.Index?.TargetTriple ?? triple;
            }
            else if (triple is not null)
            {
                return triple;
            }
        }

        return fallback;
    }

    /// <summary>The name of the one module that LLVM links the modules of a program into.</summary>
    public const string LinkedModuleName = "lto.o";

    /// <summary>Has the runtime unwind the stack for the first time while there is one thread.</summary>
    /// <remarks>
    /// The .NET of a Linux distribution may use the system's libunwind, and that of Ubuntu 26.04 does. From 1.8 on, that library
    /// opens a pipe when it first checks an address, and has no lock there (<c>_write_validate</c> of
    /// <c>src/mi/Gaddress_validator.c</c>, 1.8.3): of two threads that come to it at once, one can close the pipe that the other
    /// is about to use. The other's step fails, which ends the process with "Internal CLR error. (0x80131506)". The runtime
    /// unwinds for an exception, and to go on in optimized code in the middle of a loop, which several threads soon do here
    /// after they start. It was one compilation in about 900.
    /// </remarks>
    private static void UnwindOnce()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Reads the members of all inputs on several threads, and gives them back in the order given.</summary>
    /// <param name="sources">The inputs.</param>
    /// <param name="linkedPasses">
    /// Null to read every module by itself. Otherwise LLVM links the modules that are certainly of the program into
    /// one, which is where the first of them was, and runs these passes over it
    /// (<see cref="ModuleLoader.LoadLinked"/>): the members of IR of the objects and of the archives given whole.
    /// A member of another archive is of the program only if the link finds a use for it, which is the linker's to
    /// find; and an object of assembly is no IR.
    /// </param>
    /// <param name="machineCode">
    /// What is done with objects of AArch64's machine code. Those that are linked are none of a program for another processor,
    /// and not those of the C compiler's (<see cref="LeftOutMember.IsOfTheCompiler"/>).
    /// </param>
    /// <param name="assembly">What is to become of the assembly in modules of IR; null: it stays as it is.</param>
    /// <param name="withRecords">Whether the modules are to have the structures of their debug information (<see cref="Module.Records"/>).</param>
    public static List<LoadedInput> Load(
        IReadOnlyList<InputSource> sources, string? linkedPasses = null, MachineCodeMode machineCode = MachineCodeMode.Skip, AssemblyOptions? assembly = null,
        bool withRecords = false)
    {
        // Each parse has an LLVM context of its own, so all members can be parsed at once
        var members = new List<(int Input, InputMember Member)>();
        var linked = new List<int>();
        for (int i = 0; i < sources.Count; i++)
        {
            if (sources[i].Index is not null)
            {
                continue;
            }

            foreach (var member in sources[i].Members)
            {
                if (linkedPasses is not null && (sources[i].WholeArchive || !sources[i].IsArchive) && IsIR(member.Data.Span))
                {
                    linked.Add(members.Count);
                }

                members.Add((i, member));
            }
        }

        var modules = new Module?[members.Count];
        var leftOut = new LeftOutMember?[members.Count];
        var errors = new Exception?[members.Count];
        var isLinked = new bool[members.Count];
        var isMachineCode = new bool[members.Count];
        foreach (int n in linked)
        {
            isLinked[n] = true;
        }

        UnwindOnce();
        Parallel.For(0, members.Count, n =>
        {
            if (isLinked[n])
            {
                return;
            }

            var (name, data) = members[n].Member;
            try
            {
                if (WasmObjectReader.IsWasm(data.Span))
                {
                    // What the assembler made of a file of assembly; an object without anything in it is nothing
                    if (data.Length > 8)
                    {
                        modules[n] = WasmObjectReader.Read(data.Span, name);
                    }
                }
                else if (IsIR(data.Span))
                {
                    modules[n] = ReadIR(members[n].Member, assembly, withRecords);
                }
                else if (machineCode == MachineCodeMode.Skip)
                {
                    leftOut[n] = LeftOutMember.Of(name, data, " (--machine-code skip)");
                }
                else if (!sources[members[n].Input].IsArchive && LeftOutMember.IsOfTheCompiler(name))
                {
                    leftOut[n] = LeftOutMember.Of(name, data, ": it is for the start and the end of a program in machine code");
                }
                else if (ElfObject.Identify(data.Span) is { IsAArch64Object: true })
                {
                    // (whether the program is for this processor is only known when the others were read)
                    isMachineCode[n] = true;
                }
                else
                {
                    leftOut[n] = LeftOutMember.Of(name, data);
                }
            }
            catch (ElfException e)
            {
                errors[n] = CannotBeRead(name, e);
            }
            catch (Exception e) when (e is ModuleLoadException or WasmObjectException or LinkException)
            {
                errors[n] = e;
            }
        });

        ThrowFirst(errors);

        // The modules that are one for LLVM share one context of it, and are read and linked one after another
        if (linked.Count > 0)
        {
            var parts = new ModuleSource[linked.Count];
            for (int i = 0; i < parts.Length; i++)
            {
                parts[i] = new ModuleSource(members[linked[i]].Member.Name, members[linked[i]].Member.Data);
            }

            modules[linked[0]] = ModuleLoader.LoadLinked(parts, LinkedModuleName, linkedPasses, assembly, withRecords);
            MachineCodeObject.ReadAssembly(modules[linked[0]]!);
        }

        // What the program is for is told by its own modules, as in TargetOf, before those that an archive may have. An object
        // of machine code is nothing to a program for another processor, and no reason to refuse it, whatever is in it.
        string? other = null;
        if (Array.Exists(isMachineCode, static value => value))
        {
            var triples = new string?[sources.Count];
            for (int n = 0; n < members.Count; n++)
            {
                if (modules[n] is { TargetTriple.Length: > 0 } module)
                {
                    triples[members[n].Input] ??= module.TargetTriple;
                }
            }

            string? first = FirstTriple(sources.Select((source, i) => (source, triples[i])));
            if (first is not null && ProgramTargets.Of(first) != ProgramTarget.AArch64Linux)
            {
                other = first;
            }
        }

        Parallel.ForEach(Enumerable.Range(0, members.Count).Where(n => isMachineCode[n]), n =>
        {
            var (name, data) = members[n].Member;
            if (other is not null)
            {
                leftOut[n] = LeftOutMember.Of(name, data, $": the program is for {other}");
                return;
            }

            try
            {
                modules[n] = MachineCodeObject.Read(data, name);
            }
            catch (ElfException e)
            {
                errors[n] = CannotBeRead(name, e);
            }
        });
        ThrowFirst(errors);

        var inputs = sources.Select(static source => new LoadedInput(source, [], [])).ToList();
        for (int n = 0; n < members.Count; n++)
        {
            var input = inputs[members[n].Input];
            if (isLinked[n] && n != linked[0])
            {
                // (it is part of the one module)
            }
            else if (modules[n] is { } module)
            {
                input.Modules.Add(module);
            }
            else if (leftOut[n] is { } member)
            {
                input.LeftOut.Add(member);
            }
        }

        return inputs;
    }

    internal static Module ReadIR(InputMember member, AssemblyOptions? assembly, bool withRecords)
    {
        try
        {
            var module = ModuleLoader.Load(member.Data.Span, member.Name, assembly, withRecords);
            MachineCodeObject.ReadAssembly(module);
            return module;
        }
        catch (ElfException e)
        {
            throw CannotBeRead(member.Name, e);
        }
    }

    private static LinkException CannotBeRead(string name, ElfException error) => new($"{name} cannot be read: {error.Message}") { IsOfMachineCode = true };

    /// <summary>Throws the error of the first file that cannot be read, whichever thread came to one first.</summary>
    private static void ThrowFirst(Exception?[] errors)
    {
        if (errors.FirstOrDefault(static e => e is not null) is { } error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }
    }

    /// <summary>True for bitcode and for what looks like IR as text; false for an object of another format.</summary>
    internal static bool IsIR(ReadOnlySpan<byte> data)
    {
        if (ModuleLoader.IsBitcode(data))
        {
            return true;
        }

        // An object file begins with a magic that is no text: ELF, Wasm, Mach-O, COFF
        return data.Length >= 4 && !(data[0] == 0x7F || data[0] == 0 || data[0] >= 0xC0) && !data[..Math.Min(data.Length, 64)].Contains((byte)0);
    }
}
