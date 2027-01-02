using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Rilica.TestSupport;
using Rilica.Wasm;

namespace Rilica.Compiler.Tests;

/// <summary>What the conformance programs import: <c>emit</c>, which reports a value.</summary>
public static class ConformanceHost
{
    [ThreadStatic]
    private static List<long>? t_output;

    public static void emit(long value) => (t_output ??= []).Add(value);

    public static List<long> Take()
    {
        var output = t_output ?? [];
        t_output = null;
        return output;
    }
}

/// <summary>
/// The same C program run two ways: compiled by the host's clang to the host's own code, and compiled by clang to
/// bitcode and by Rilica to CIL. Each program reports values through <c>emit</c>, and the two runs must report the
/// same ones. The programs keep to what the host and both targets of the toolkit define alike: an integer of 64 bits
/// is a <c>long long</c>, since a <c>long</c> has 32 where pointers have 32, and nothing depends on a pointer's size.
/// </summary>
public class ConformanceTests
{
    private static readonly ConcurrentDictionary<string, Lazy<long[]>> s_native = new();

    /// <summary>
    /// The options of a program for a triple. The programs take a <c>char</c> to be signed, as it is on the host and
    /// for WebAssembly, and as it is not on AArch64. Clang knows <c>musttail</c> for WebAssembly only where it may use
    /// the instructions for such calls, and otherwise makes calls of them that no stack has room for.
    /// </summary>
    internal static string[] OptionsFor(string program, string triple, params string[] options) =>
        triple == Clang.TripleAArch64 ? [.. options, "-fsigned-char"] : program == TailCalls ? [.. options, "-mtail-call"] : options;

    private const string TailCalls = "tail_calls.c";

    public static TheoryData<string, string, string> Programs()
    {
        var data = new TheoryData<string, string, string>();
        foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Programs"), "*.c").Order(StringComparer.Ordinal))
        {
            foreach (string triple in new[] { Clang.Triple, Clang.Triple32, Clang.TripleAArch64 })
            {
                foreach (string level in new[] { "-O0", "-O1", "-O2", "-Os" })
                {
                    data.Add(Path.GetFileName(file), level, triple);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Programs))]
    public void RunsAsTheNativeProgramDoes(string program, string optimization, string triple)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        string source = File.ReadAllText(path);
        long[] expected = Native(path);
        Assert.NotEmpty(expected);

        using var compiled = CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = OptionsFor(program, triple, optimization),
            Triple = triple,
            Compile = options => options.ImportBindings["env"] =
                new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!),
        });

        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// With its state in an object that every function takes, a program does what it does with its state in static
    /// fields.
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsAndTriples))]
    public void RunsTheSameWithItsStateAsAnObject(string program, string triple)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        using var compiled = CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = OptionsFor(program, triple, "-O1"),
            Triple = triple,
            Compile = options =>
            {
                options.StateMode = StateMode.Instance;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });

        Assert.NotNull(compiled.State);
        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);

        // The state is the only object that a function has. Where it calls through a pointer it first looks the pointer up, by
        // jumps, and the state is pushed after them
        Assert.Empty(MethodCode.ObjectsAtJumps(compiled));
    }

    /// <summary>
    /// With a memory of at most 4 GiB, whose pointers of 64 bits are cut to 32 where they are used and not masked,
    /// a program does what it does with a mask.
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsAndLevels))]
    public void RunsTheSameWithPointersCutTo32Bits(string program, string optimization)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        using var compiled = CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = OptionsFor(program, Clang.Triple, optimization),
            Link = options => options.MaxMemory = 1L << 32,
            Compile = options => options.ImportBindings["env"] =
                new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!),
        });

        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// With pointers that are addresses of the host (<see cref="Linker.AddressModel.Host"/>), a program does what it
    /// does in a memory of its own.
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsWithHostAddresses))]
    public void RunsTheSameWithAddressesOfTheHost(string program, string optimization, string triple, StateMode mode)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        using var compiled = CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = OptionsFor(program, triple, optimization),
            Triple = triple,
            Link = options => options.AddressModel = Linker.AddressModel.Host,
            Compile = options =>
            {
                options.StateMode = mode;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });

        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
        Assert.Empty(MethodCode.ObjectsAtJumps(compiled));
    }

    public static TheoryData<string, string, string, StateMode> ProgramsWithHostAddresses()
    {
        var data = new TheoryData<string, string, string, StateMode>();
        foreach (string program in ProgramNames())
        {
            foreach (string triple in new[] { Clang.Triple, Clang.TripleAArch64 })
            {
                foreach (string level in new[] { "-O0", "-O1", "-O2", "-Os" })
                {
                    data.Add(program, level, triple, StateMode.Static);
                }

                data.Add(program, "-O1", triple, StateMode.Instance);
            }
        }

        return data;
    }

    public static TheoryData<string, string> ProgramsAndLevels()
    {
        var data = new TheoryData<string, string>();
        foreach (string program in ProgramNames())
        {
            data.Add(program, "-O1");
            data.Add(program, "-O2");
        }

        return data;
    }

    /// <summary>
    /// Compiled for Rulidot's host and started as that host starts a program, a program does what it does on
    /// Rilica's own runtime: the code is the same, and what is around it is the host's.
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsAndStateModes))]
    public void RunsTheSameOnRulidotsHost(string program, StateMode mode)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        using var compiled = RulidotProgram.Build(File.ReadAllText(path), new RulidotProgram.Options
        {
            ClangOptions = OptionsFor(program, Clang.Triple, "-O2"),
            Compile = options => options.StateMode = mode,
        });

        var instance = compiled.Instantiate(new Dictionary<(string, string), Delegate> { [("env", "emit")] = new Action<long>(ConformanceHost.emit) });
        Assert.Equal(mode == StateMode.Instance, instance.State is not null);
        ConformanceHost.Take();
        instance.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
    }

    public static TheoryData<string, StateMode> ProgramsAndStateModes()
    {
        var data = new TheoryData<string, StateMode>();
        foreach (string program in ProgramNames())
        {
            // (the description of a module for Rulidot's host has no type for a vector in a function's signature)
            if (program is "vectors.c" or "wide_vectors.c")
            {
                continue;
            }

            data.Add(program, StateMode.Static);
            data.Add(program, StateMode.Instance);
        }

        return data;
    }

    public static TheoryData<string, string> ProgramsAndTriples()
    {
        var data = new TheoryData<string, string>();
        foreach (string program in ProgramNames())
        {
            data.Add(program, Clang.Triple);
            data.Add(program, Clang.Triple32);
            data.Add(program, Clang.TripleAArch64);
        }

        return data;
    }

    /// <summary>
    /// Compiled by clang to an object of WebAssembly in place of bitcode, and read from that, a program does what
    /// it does natively. These are the programs whose objects call nothing but <see cref="Multiplication"/> that they
    /// do not define: clang's back end leaves the arithmetic of 128 bits and the functions of <c>math.h</c> to a
    /// library, and the copying and filling of memory too unless it may use the instructions for them.
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsAsObjects))]
    public void RunsTheSameReadFromAnObjectOfWebAssembly(string program, string optimization, string triple, string feature) =>
        RunFromObject(program, optimization, triple, feature, Linker.AddressModel.Isolated);

    /// <summary>The same with addresses of the host: an object computes its addresses as numbers of 64 bits.</summary>
    [Theory]
    [MemberData(nameof(ObjectsWithHostAddresses))]
    public void RunsTheSameReadFromAnObjectWithAddressesOfTheHost(string program, string optimization) =>
        RunFromObject(program, optimization, Clang.Triple, feature: "", Linker.AddressModel.Host);

    /// <summary>The one function of that library that clang 23 calls for <c>control.c</c>, whose loops it computes at once.</summary>
    private const string Multiplication = """

        __int128 __multi3(__int128 a, __int128 b)
        {
            unsigned long long x = a, y = b, low = (x & 0xffffffff) * (y & 0xffffffff);
            unsigned long long middle = (x >> 32) * (y & 0xffffffff) + (low >> 32), other = (x & 0xffffffff) * (y >> 32) + (middle & 0xffffffff);
            unsigned long long high = (x >> 32) * (y >> 32) + (middle >> 32) + (other >> 32) + x * (unsigned long long)(b >> 64) + (unsigned long long)(a >> 64) * y;
            return (__int128)((unsigned __int128)high << 64 | (other << 32 | (low & 0xffffffff)));
        }
        """;

    private static void RunFromObject(string program, string optimization, string triple, string feature, Linker.AddressModel model)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        string[] options = OptionsFor(
            program, triple, [optimization, "-ffreestanding", "-fno-builtin", "-nostdlib", "-mbulk-memory", .. feature.Length > 0 ? [feature] : Array.Empty<string>()]);
        var module = WasmObjectReader.Read(Clang.Run(File.ReadAllText(path) + Multiplication, "input.c", options, triple), program);
        using var compiled = CompiledProgram.Build([module], new CompiledProgram.Options
        {
            Triple = triple,
            Link = options => options.AddressModel = model,
            Compile = options => options.ImportBindings["env"] =
                new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!),
        });

        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
    }

    private static readonly string[] s_programsAsObjects =
        ["addresses.c", "aliases.c", "arithmetic.c", "atomics.c", "calls.c", "conditions.c", "control.c", "floats.c", "memory.c", "phi.c", "relocations.c", "reuse.c", "stack.c", TailCalls];

    public static TheoryData<string, string> ObjectsWithHostAddresses()
    {
        var data = new TheoryData<string, string>();
        foreach (string program in s_programsAsObjects)
        {
            data.Add(program, "-O0");
            data.Add(program, "-O2");
        }

        return data;
    }

    public static TheoryData<string, string, string, string> ProgramsAsObjects()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (string triple in new[] { Clang.Triple, Clang.Triple32 })
        {
            foreach (string level in new[] { "-O0", "-O1", "-O2", "-Os" })
            {
                foreach (string program in s_programsAsObjects)
                {
                    data.Add(program, level, triple, "");
                }
            }

            // The conversions that do not trap are instructions of their own
            data.Add("floats.c", "-O2", triple, "-mnontrapping-fptoint");
        }

        return data;
    }

    public static TheoryData<string> ProgramNames() =>
        [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Programs"), "*.c").Select(static file => Path.GetFileName(file)!).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Where values are held does not change what a program does: with every value in a local of its own, with
    /// values kept on the stack, and with locals shared.
    /// </summary>
    [Theory]
    [InlineData("calls.c", false, false, Clang.Triple)]
    [InlineData("calls.c", true, false, Clang.Triple)]
    [InlineData("calls.c", false, true, Clang.Triple)]
    [InlineData("builtins.c", false, false, Clang.Triple)]
    [InlineData("builtins.c", true, false, Clang.Triple)]
    [InlineData("builtins.c", false, true, Clang.Triple)]
    [InlineData("phi.c", false, true, Clang.Triple)]
    [InlineData("memory.c", true, false, Clang.Triple)]
    [InlineData("calls.c", false, false, Clang.Triple32)]
    [InlineData("calls.c", true, false, Clang.Triple32)]
    [InlineData("calls.c", false, true, Clang.Triple32)]
    [InlineData("memory.c", true, false, Clang.Triple32)]
    [InlineData("stack.c", false, false, Clang.Triple32)]
    [InlineData("structs.c", false, false, Clang.TripleAArch64)]
    [InlineData("structs.c", true, false, Clang.TripleAArch64)]
    [InlineData("structs.c", false, true, Clang.TripleAArch64)]
    [InlineData("varargs.c", false, false, Clang.TripleAArch64)]
    [InlineData("varargs.c", true, false, Clang.TripleAArch64)]
    [InlineData("varargs.c", false, true, Clang.TripleAArch64)]
    [InlineData("tail_calls.c", false, false, Clang.TripleAArch64)]
    [InlineData("tail_calls.c", true, false, Clang.Triple)]
    public void RunsTheSameWhereverValuesAreHeld(string program, bool keepOnStack, bool shareLocals, string triple)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        using var compiled = CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = OptionsFor(program, triple, "-O1"),
            Triple = triple,
            Compile = options =>
            {
                options.KeepValuesOnStack = keepOnStack;
                options.ShareLocals = shareLocals;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });

        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// The atomic operations compiled as what they are, for a program that several threads run, give what the plain
    /// ones give when one thread runs it.
    /// </summary>
    [Theory]
    [InlineData("atomics.c", "-O0", Clang.Triple)]
    [InlineData("atomics.c", "-O2", Clang.Triple)]
    [InlineData("atomics.c", "-O0", Clang.Triple32)]
    [InlineData("atomics.c", "-O2", Clang.Triple32)]
    [InlineData("atomic_floats.c", "-O0", Clang.Triple)]
    [InlineData("atomic_floats.c", "-O2", Clang.Triple)]
    [InlineData("atomic_floats.c", "-O0", Clang.Triple32)]
    [InlineData("atomic_floats.c", "-O2", Clang.Triple32)]
    public void RunsAtomicOperationsAsInterlockedOnes(string program, string optimization, string triple)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        long[] expected = Native(path);
        using var compiled = CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = [optimization],
            Triple = triple,
            Compile = options =>
            {
                options.Atomics = true;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });

        ConformanceHost.Take();
        compiled.Call("run");
        long[] actual = [.. ConformanceHost.Take()];
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// What the program emits when it is the host's own code. Not every host's C makes what every program is written of
    /// (that of Windows has no __float128 and no roundeven, does not link a division of 128 bits, and lays out the fields
    /// of bits otherwise; the linkers of Windows and macOS name no bounds of a section): what such a program emits on
    /// Linux is recorded next to it, and is what counts on the others.
    /// </summary>
    private static long[] Native(string path) => s_native.GetOrAdd(path, static p => new Lazy<long[]>(() =>
    {
        string recorded = Path.ChangeExtension(p, ".expected");
        return !OperatingSystem.IsLinux() && File.Exists(recorded) ? Parse(File.ReadAllText(recorded)) : RunNative(p);
    })).Value;

    private static long[] Parse(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => long.Parse(line, CultureInfo.InvariantCulture))];

    /// <summary>
    /// A record is what the program emits today. (Where it is not, for the program has changed, the values that are
    /// expected here, one a line, are the new record.)
    /// </summary>
    [Theory]
    [MemberData(nameof(RecordedPrograms))]
    public void WhatIsRecordedOfAProgramIsWhatItEmits(string program)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "What is recorded is what the programs emit on Linux.");
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        Assert.Equal(Native(path), Parse(File.ReadAllText(Path.ChangeExtension(path, ".expected"))));
    }

    public static TheoryData<string> RecordedPrograms() =>
        [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Programs"), "*.expected").Select(static file => Path.GetFileName(Path.ChangeExtension(file, ".c"))).Order(StringComparer.Ordinal)];

    /// <summary>Builds the program for the host with a <c>main</c> that prints what it emits, and runs it.</summary>
    private static long[] RunNative(string path)
    {
        string clang = Clang.Path ?? throw new InvalidOperationException("clang was not found (PATH, or RILICA_CLANG)");
        string directory = Directory.CreateTempSubdirectory("rilica-native-").FullName;
        try
        {
            string harness = Path.Combine(directory, "harness.c");
            string executable = Path.Combine(directory, "program");
            File.WriteAllText(
                harness,
                """
                #include <stdio.h>
                void run(void);
                void emit(long long value) { printf("%lld\n", value); }
                int main(void) { run(); return 0; }
                """);

            // (the mathematics of C are a library of its own but on Windows, where there is none of that name)
            string[] libraries = OperatingSystem.IsWindows() ? [] : ["-lm"];

            // (macOS links pointers at any address only so: relocations.c has some that are not aligned)
            string[] unaligned = OperatingSystem.IsMacOS() ? ["-Wl,-no_fixup_chains"] : [];
            Run(clang, [.. Clang.NativeOptions, .. unaligned, "-O1", "-w", "-o", executable, path, harness, .. libraries]);
            return Parse(Run(executable, []));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Run(string file, string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{file} failed ({process.ExitCode}):\n{errors.Result}");
        }

        return output;
    }
}
