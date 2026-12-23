using System.Text;
using Rilica.Compiler.Rulidot;
using Rilica.Linker;
using Rilica.Linker.Script;
using Rilica.TestSupport;
using Rulidot.Kernel.Modules;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The C that links the hooks of C# libraries into a kernel (<c>eng/kernel/rulidot/hooks.c</c>, with
/// <c>modules.c</c>), in a kernel of the tests' own: one that has the few functions of Linux that the C calls, an
/// initcall of the level at which Linux makes its files of procfs, and a linker script that places the initcalls as
/// Linux's does. The provider and the list of the hooks are made of a library as for a real kernel, and the kernel
/// is compiled for Rulidot's host and started as that host starts one.
/// </summary>
public class KernelHookTests
{
    private static readonly KernelModuleApi s_api = KernelModuleApi.Read(CSharp.KernelModulesApi, "the stand-in");

    /// <summary>What the kernel's build has before the C of this repository: the page of the parts' words (Rulidot's <c>--emit-cpu</c>).</summary>
    private const string Words = """
        static char words[4096];
        char *rulidot_cpu_words(void) { return words; }

        """;

    private const string Kernel = """
        #include <stdarg.h>
        #include <stdint.h>

        struct seq_file { char content[1024]; unsigned long count; };
        struct proc_dir_entry { char name[256]; unsigned short mode; int (*show)(struct seq_file *, void *); };

        char kernel_log[1024];
        long kernel_log_length;
        struct proc_dir_entry proc_files[8];
        int proc_count;
        int proc_limit = 8;
        int64_t kernel_clock = 5000000000;

        int64_t ktime_get(void) { return kernel_clock; }

        /* The one format that the hooks' lines are logged with, and the level's digits as printk has them for others */
        int _printk(const char *format, ...)
        {
            va_list arguments;
            const char *text;

            va_start(arguments, format);
            text = va_arg(arguments, const char *);
            va_end(arguments);
            if (format[0] != '%' || format[1] != 's' || format[2] != '\n' || format[3])
                text = "(another format)";
            while (*text)
                kernel_log[kernel_log_length++] = *text++;
            kernel_log[kernel_log_length++] = '\n';
            return 0;
        }

        struct proc_dir_entry *proc_create_single_data(const char *name, unsigned short mode, struct proc_dir_entry *parent,
                                                       int (*show)(struct seq_file *, void *), void *data)
        {
            struct proc_dir_entry *entry;
            int i = 0;

            if (proc_count >= proc_limit || parent || data)
                return 0;
            entry = &proc_files[proc_count++];
            while ((entry->name[i] = name[i]))
                i++;
            entry->mode = mode;
            entry->show = show;
            return entry;
        }

        int seq_write(struct seq_file *file, const void *data, unsigned long length)
        {
            for (unsigned long i = 0; i < length; i++)
                file->content[file->count++] = ((const char *)data)[i];
            return 0;
        }

        /* Linux's own file of that level: fs_initcall(proc_version_init) */
        static int version_show(struct seq_file *file, void *unused) { return 0; }
        static int proc_version_init(void) { proc_create_single_data("version", 0, 0, version_show, 0); return 0; }
        __attribute__((section(".initcall5.init"), used))
        static int (*const version_initcall)(void) = proc_version_init;

        extern int (*const __initcall_start[])(void);
        extern int (*const __initcall_end[])(void);

        /* The initcalls in the order the linker script placed them; the first error, as a log of them would show it */
        int boot(void)
        {
            int first = 0;

            for (int (*const *call)(void) = __initcall_start; call < __initcall_end; call++) {
                int result = (*call)();
                if (result && !first)
                    first = result;
            }
            return first;
        }

        struct seq_file reading;
        int read_file(int index)
        {
            reading.count = 0;
            return proc_files[index].show(&reading, 0);
        }
        """;

    /// <summary>The placement of the initcalls of Linux's script: within a level, the plain ones before the late ones.</summary>
    private const string Script = """
        SECTIONS
        {
          . = 0x10000;
          .rodata : { *(.rodata .rodata.*) }
          .data : { *(.data .data.*) }
          .init.data : {
            __initcall_start = .;
            KEEP(*(.initcall5.init)) KEEP(*(.initcall5s.init))
            __initcall_end = .;
          }
          .bss : { *(.bss .bss.*) *(COMMON) }
          . = ALIGN(16);
          . = . + 0x10000;
          __stack_pointer = .;
        }
        """;

    private const string Probe = """
        using System;
        using Rulidot.Kernel.Modules;

        public static class Probe
        {
            private static int Write(Span<byte> output, string text) => System.Text.Encoding.UTF8.GetBytes(text, output);

            [KernelInit]
            public static int Ready(Span<byte> output, long time) => Write(output, "Probe ready 100%s");

            [ProcFile("probe_time")]
            public static int Time(Span<byte> output, long time) => Write(output, $"time {time}\n");

            [KernelInit]
            public static int Quiet(Span<byte> output, long time) => 0;

            [ProcFile("probe_empty")]
            public static int Empty(Span<byte> output, long time) => 0;

            [ProcFile("probe_error")]
            public static int Error(Span<byte> output, long time) => -28;

            [ProcFile("probe_throws")]
            public static int Throws(Span<byte> output, long time) => throw new InvalidOperationException();

            [ProcFile("probe_full")]
            public static int Full(Span<byte> output, long time)
            {
                output.Fill((byte)'x');
                return output.Length;
            }
        }
        """;

    private static string Glue(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Rulidot", name));

    private sealed class Booted(RulidotProgram program, RulidotProgram.Instance instance, ModuleImports imports) : IDisposable
    {
        public RulidotProgram Program => program;

        public RulidotProgram.Instance Instance => instance;

        public ModuleImports Imports => imports;

        public unsafe ReadOnlySpan<byte> Memory(long address, int length) => new((byte*)instance.Memory.Pointer + address, length);

        public string Text(long address)
        {
            var bytes = Memory(address, 1024);
            return Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
        }

        public string Log => Encoding.UTF8.GetString(Memory(instance.Global("kernel_log"), (int)instance.Function<Func<long>>("log_length")()));

        /// <summary>The files of procfs, in the order they were made: each a name and a mode.</summary>
        public (string Name, int Mode)[] Files
        {
            get
            {
                // struct proc_dir_entry: 256 bytes of the name, the mode, the function
                const int EntrySize = 272;
                long files = instance.Global("proc_files");
                int count = instance.ReadInt32(instance.Global("proc_count"));
                var result = new (string, int)[count];
                for (int i = 0; i < count; i++)
                {
                    result[i] = (Text(files + (i * EntrySize)), BitConverter.ToUInt16(Memory(files + (i * EntrySize) + 256, 2)));
                }

                return result;
            }
        }

        /// <summary>Reads a file as procfs does: the function's result, and what it wrote.</summary>
        public (int Result, string Content) Read(int file)
        {
            int result = instance.Call<int>("read_file", file);
            long reading = instance.Global("reading");
            int count = (int)BitConverter.ToInt64(Memory(reading + 1024, 8));
            return (result, Encoding.UTF8.GetString(Memory(reading, count)));
        }

        public void Dispose() => program.Dispose();
    }

    /// <summary>
    /// Makes of a library what the kernel's build makes of it, compiles the kernel with it, and has an instance with
    /// its memory told to the hooks' object, as the host tells it before the kernel runs.
    /// </summary>
    private static Booted Start(string library, StateMode mode = StateMode.Static, string extraKernel = "")
    {
        byte[] image = CSharp.CompileLibrary("Probe", library);
        var modules = KernelModules.Read(s_api, [("Probe.dll", image)]);
        var options = new RulidotProgram.Options
        {
            ClangOptions = ["-Wall", "-Werror"],
            Link = link =>
            {
                link.Script = ScriptParser.Parse(Script, "the script of a test");
                link.Exports.AddRange(["kernel_log", "proc_files", "proc_count", "proc_limit", "reading"]);
            },
            Compile = compile => compile.StateMode = mode,
        };
        options.Libraries.Add(image);
        options.ProviderImages.Add(modules.WriteHooksProvider()!);

        // The kernel's side as its build compiles it: one unit of the page, the parts' functions, the list and the
        // hooks' C. It is linked before the kernel here: the order of the initcalls is the script's
        string glue = Words + Glue("modules.c") + modules.WriteHookList() + Glue("hooks.c");
        var program = RulidotProgram.Build([glue, Kernel + "long log_length(void) { return kernel_log_length; }\n" + extraKernel], options);

        // The parts that are not there in a test answer nothing
        var stubs = program.Description.Imports
            .Where(static import => import.Module != KernelModules.HooksModule)
            .ToDictionary(static import => (import.Module, import.Name), static _ => new RulidotProgram.Stub(0, Returns: true));
        var instance = program.Instantiate(stubs: stubs);
        var imports = Assert.IsType<ModuleImports>(instance.Opened[KernelModules.HooksModule]);
        imports.Attach(instance.Memory.Pointer, (ulong)instance.Memory.Size);
        return new Booted(program, instance, imports);
    }

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void AKernelRunsTheHooksOfItsInitializationAndHasTheFiles(StateMode mode)
    {
        using var kernel = Start(Probe, mode);
        Assert.Equal("rulidot_modules=Rulidot.Kernel.Generated.Hooks", kernel.Program.Literal("StaticImports"));
        Assert.Equal(0, kernel.Instance.Call<int>("boot"));

        // A hook's line is logged as it is, whatever is in it; a hook that wrote nothing logs nothing
        Assert.Equal("Probe ready 100%s\n", kernel.Log);

        // The files are made after Linux's own of that level, read-only, in the order of the hooks
        Assert.Equal(
            [("version", 0), ("probe_time", 0x124), ("probe_empty", 0x124), ("probe_error", 0x124), ("probe_throws", 0x124), ("probe_full", 0x124)],
            kernel.Files);

        // A file's content is what its method writes, with the kernel's clock; its error is the read's
        Assert.Equal((0, "time 5000000000\n"), kernel.Read(1));
        Assert.Equal((0, ""), kernel.Read(2));
        Assert.Equal((-28, ""), kernel.Read(3));
        Assert.Equal((-5, ""), kernel.Read(4));
        Assert.Equal((0, new string('x', ModuleImports.Capacity)), kernel.Read(5));
    }

    [Fact]
    public void TheHostSpeaksWithTheHooksPartThroughTheKernel()
    {
        using var kernel = Start(Probe);
        var instance = kernel.Instance;

        // The part's exports, as the host's KernelPart asks for them: the page it shares with the others, an option,
        // what it is in a few words, and the end
        long words = instance.Function<Func<long>>("rulidot_modules_words")();
        Assert.Equal(instance.Function<Func<long>>("rulidot_cpu_words")(), words);
        Assert.Equal(0, instance.Function<Func<int>>("rulidot_modules_option")());
        Assert.Equal(17, instance.Function<Func<int, int, int>>("rulidot_modules_text")(0, 0));
        Assert.Equal("C# kernel modules", kernel.Text(words));
        Assert.Equal(-1, instance.Function<Func<int, int, int>>("rulidot_modules_text")(1, 0));
        instance.Function<Action>("rulidot_modules_close")();
        Assert.Equal(1, kernel.Imports.Closed);
    }

    [Fact]
    public void AHookOfTheInitializationThatFailsEndsItBeforeAnyFileIsMade()
    {
        const string Failing = """
            using System;
            using Rulidot.Kernel.Modules;

            public static class Probe
            {
                [ProcFile("never")]
                public static int Never(Span<byte> output, long time) => 0;

                [KernelInit]
                public static int Fails(Span<byte> output, long time) => -22;

                [KernelInit]
                public static int Late(Span<byte> output, long time) => System.Text.Encoding.UTF8.GetBytes("too late", output);
            }
            """;
        using var kernel = Start(Failing);

        // The initcall's result is the hook's, and Linux goes on with what it has
        Assert.Equal(-22, kernel.Instance.Call<int>("boot"));
        Assert.Equal("", kernel.Log);
        Assert.Equal([("version", 0)], kernel.Files);
    }

    [Fact]
    public void AFileThatProcfsDoesNotMakeEndsTheInitializationWithNoMemory()
    {
        using var kernel = Start(Probe);
        kernel.Instance.WriteInt32(kernel.Instance.Global("proc_limit"), 2);
        Assert.Equal(-12, kernel.Instance.Call<int>("boot"));
        Assert.Equal([("version", 0), ("probe_time", 0x124)], kernel.Files);
    }

    [Fact]
    public void AKernelWithoutHooksOfOneKindIsCompiledWithoutWarnings()
    {
        // (the C is compiled as the kernel's build compiles it, with every warning an error)
        const string FilesOnly = """
            using System;
            using Rulidot.Kernel.Modules;

            public static class Probe
            {
                [ProcFile("only")]
                public static int Only(Span<byte> output, long time) => 0;
            }
            """;
        using (var kernel = Start(FilesOnly))
        {
            Assert.Equal(0, kernel.Instance.Call<int>("boot"));
            Assert.Equal([("version", 0), ("only", 0x124)], kernel.Files);
        }

        const string InitOnly = """
            using System;
            using Rulidot.Kernel.Modules;

            public static class Probe
            {
                [KernelInit]
                public static int Only(Span<byte> output, long time) => System.Text.Encoding.UTF8.GetBytes("only", output);
            }
            """;
        using (var kernel = Start(InitOnly))
        {
            Assert.Equal(0, kernel.Instance.Call<int>("boot"));
            Assert.Equal("only\n", kernel.Log);
            Assert.Equal([("version", 0)], kernel.Files);
        }
    }
}
