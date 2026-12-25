using System.Text;
using Rilica.Compiler;
using Rilica.TestSupport;

namespace Rilica.Wasi.Tests;

/// <summary>
/// A C program compiled for WASI with its imports bound to the host of <c>Rilica.Wasi</c>, and a host for it whose
/// standard streams the test reads.
/// </summary>
internal sealed class WasiProgram : IDisposable
{
    private static readonly ImportBinding s_binding = new(typeof(WasiSnapshotPreview1).Assembly.GetName().Name!, typeof(WasiSnapshotPreview1).FullName!);
    private static readonly ReferenceAssembly s_reference = ReferenceAssembly.Read(
        File.ReadAllBytes(typeof(WasiSnapshotPreview1).Assembly.Location), typeof(WasiSnapshotPreview1).Assembly.Location);

    /// <summary>Binds the functions of WASI to the host, and has the compiler look whether the host has all that is imported.</summary>
    private static void Bind(CompilerOptions options)
    {
        options.ImportBindings["wasi_snapshot_preview1"] = s_binding;
        options.References.Add(s_reference);
    }

    private readonly MemoryStream _output = new(), _error = new();

    private WasiProgram(CompiledProgram program)
    {
        Program = program;

        // The program's allocator asks for memory as it needs it
        program.Memory.Maximum = Math.Min(program.Memory.Capacity, 1L << 30);
        Host = new WasiHost(program.Memory) { StandardInput = Stream.Null, StandardOutput = _output, StandardError = _error };
        Host.Arguments.Add("program");
    }

    public CompiledProgram Program { get; }
    public WasiHost Host { get; }

    public string Output => Encoding.UTF8.GetString(_output.ToArray());
    public string Error => Encoding.UTF8.GetString(_error.ToArray());

    /// <summary>The declarations a program without a C library calls the host by.</summary>
    public const string Declarations =
        """
        #define WASI(name) __attribute__((import_module("wasi_snapshot_preview1"), import_name(#name)))
        typedef unsigned char u8;
        typedef unsigned short u16;
        typedef unsigned u32;
        typedef unsigned long long u64;
        typedef long long s64;
        typedef struct { const void *buffer; u32 length; } iovec;

        WASI(args_sizes_get) int args_sizes_get(u32 *count, u32 *size);
        WASI(args_get) int args_get(char **pointers, char *buffer);
        WASI(environ_sizes_get) int environ_sizes_get(u32 *count, u32 *size);
        WASI(environ_get) int environ_get(char **pointers, char *buffer);
        WASI(clock_time_get) int clock_time_get(int clock, u64 precision, u64 *time);
        WASI(clock_res_get) int clock_res_get(int clock, u64 *resolution);
        WASI(random_get) int random_get(void *buffer, u32 length);
        WASI(poll_oneoff) int poll_oneoff(const void *subscriptions, void *events, u32 count, u32 *stored);
        WASI(proc_exit) _Noreturn void proc_exit(int code);
        WASI(fd_write) int fd_write(int fd, const iovec *vectors, int count, u32 *written);
        WASI(fd_read) int fd_read(int fd, const iovec *vectors, int count, u32 *read);
        WASI(fd_pwrite) int fd_pwrite(int fd, const iovec *vectors, int count, u64 offset, u32 *written);
        WASI(fd_pread) int fd_pread(int fd, const iovec *vectors, int count, u64 offset, u32 *read);
        WASI(fd_seek) int fd_seek(int fd, s64 offset, int whence, u64 *position);
        WASI(fd_tell) int fd_tell(int fd, u64 *position);
        WASI(fd_close) int fd_close(int fd);
        WASI(fd_fdstat_get) int fd_fdstat_get(int fd, void *stat);
        WASI(fd_filestat_get) int fd_filestat_get(int fd, void *stat);
        WASI(fd_filestat_set_size) int fd_filestat_set_size(int fd, u64 size);
        WASI(fd_prestat_get) int fd_prestat_get(int fd, void *prestat);
        WASI(fd_prestat_dir_name) int fd_prestat_dir_name(int fd, char *path, u32 length);
        WASI(fd_readdir) int fd_readdir(int fd, void *buffer, u32 length, u64 cookie, u32 *used);
        WASI(path_open) int path_open(int directory, int lookup, const char *path, u32 length, int open, u64 rights, u64 inheriting, int flags, int *opened);
        WASI(path_filestat_get) int path_filestat_get(int directory, int lookup, const char *path, u32 length, void *stat);
        WASI(path_create_directory) int path_create_directory(int directory, const char *path, u32 length);
        WASI(path_remove_directory) int path_remove_directory(int directory, const char *path, u32 length);
        WASI(path_unlink_file) int path_unlink_file(int directory, const char *path, u32 length);
        WASI(path_rename) int path_rename(int directory, const char *path, u32 length, int new_directory, const char *new_path, u32 new_length);

        static u32 length_of(const char *text) { u32 n = 0; while (text[n]) n++; return n; }
        static void print(int fd, const char *text) { iovec v = { text, length_of(text) }; u32 written; fd_write(fd, &v, 1, &written); }

        """;

    /// <summary>A program that calls the host itself, with no C library: every function of it can be called.</summary>
    public static WasiProgram BuildFreestanding(string source) => new(CompiledProgram.Build(Declarations + source, new CompiledProgram.Options
    {
        Triple = Clang.Triple32,
        Compile = Bind,
    }));

    /// <summary>A program linked with wasi-libc: its start is <c>_start</c>, which <see cref="Run"/> calls.</summary>
    public static WasiProgram BuildWithLibc(string source, params string[] clangOptions) => BuildWithLibc(source, [], clangOptions);

    /// <summary>
    /// A program linked with wasi-libc and, before it, with other libraries of the sysroot: what a library before
    /// another defines is taken from it (<c>libc-printscan-long-double.a</c> has a printf that prints long doubles).
    /// </summary>
    public static WasiProgram BuildWithLibc(string source, string[] libraries, string[] clangOptions) =>
        BuildWithLibc(source, "program.c", libraries, clangOptions);

    /// <summary>A program of C++ linked with wasi-libc and, before it, with the libraries named (libc++, libc++abi).</summary>
    public static WasiProgram BuildCxxWithLibc(string source, params string[] libraries) =>
        BuildWithLibc(source, "program.cpp", libraries, ["-fno-exceptions"]);

    private static WasiProgram BuildWithLibc(string source, string fileName, string[] libraries, string[] clangOptions)
    {
        Assert.SkipWhen(WasiSdk.Sysroot is null, "The sysroot of wasi-sdk is not there (eng/wasi/fetch-sysroot.sh fetches it).");
        var options = new CompiledProgram.Options
        {
            Compile = Bind,
        };
        foreach (string library in libraries)
        {
            options.Archives.Add(WasiSdk.ReadArchive(library));
        }

        options.Archives.Add(WasiSdk.ReadArchive("libc.a"));
        return new WasiProgram(CompiledProgram.Build([WasiSdk.Compile(source, fileName, clangOptions), WasiSdk.ReadObject("crt1-command.o")], options));
    }

    /// <summary>Runs the program from its start to its end, and returns the code it ended with.</summary>
    public int Run() => Host.Run(() => Program.Call("_start"));

    /// <summary>Calls a function of a program without a C library.</summary>
    public T Call<T>(string name, params object[] arguments)
    {
        using var scope = Host.Enter();
        return Program.Call<T>(name, arguments);
    }

    public void Dispose()
    {
        Host.Dispose();
        Program.Dispose();
    }
}
