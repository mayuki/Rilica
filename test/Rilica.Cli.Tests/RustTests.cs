using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Rilica.LinuxSyscalls;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>
/// Programs and libraries of Rust with its standard library, whose panics unwind: all of it is compiled as bitcode but for
/// <c>compiler_builtins</c>, which rustc always makes machine code of.
/// </summary>
public sealed class RustTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-rust-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void SkipWithoutRust()
    {
        Assert.SkipWhen(MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");
        Assert.SkipWhen(Rust.Missing is not null, Rust.Missing ?? "");
    }

    private static string Script
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(directory.FullName, "Rilica.slnx")))
            {
                directory = directory.Parent!;
            }

            return Path.Combine(directory.FullName, "eng", "rust", "rilica-cc.sh");
        }
    }

    private static (int ExitCode, string Output, string Error) Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        process.WaitForExit();
        return (process.ExitCode, output.Result, error.Result);
    }

    [Fact]
    public void TheLinkerFindsTheLibraries()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "eng/rust/rilica-cc.sh is a script of the shell.");
        string sysroot = Path.Combine(_directory, "sys root"), libraries = Path.Combine(_directory, "it's here"), output = Path.Combine(_directory, "program");
        foreach (string file in (string[])[$"{sysroot}/lib/libc.a", $"{sysroot}/lib/crt1.o", $"{sysroot}/lib/libc++.a", $"{sysroot}/lib/libc++abi.a", $"{libraries}/libz.a", $"{_directory}/main.o"])
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
        }

        // What rilica would be given, an argument a line
        string printer = Path.Combine(_directory, "print.sh");
        File.WriteAllText(printer, "for a; do echo \"$a\"; done");
        (int, string[], string) Link(params string[] arguments)
        {
            var (code, written, error) = Run("env", ["RILICA_MUSL_SYSROOT=" + sysroot, "RILICA=sh " + printer, Script, .. arguments]);
            return (code, written.Split('\n', StringSplitOptions.RemoveEmptyEntries), error);
        }

        string[] end = [$"{sysroot}/lib/crt1.o", $"{sysroot}/lib/libc.a", "--executable", "-o", $"{output}.dll"];

        // (a library may be named before its directory. That of C++ has the name that it has with gcc)
        var (code, given, error) = Link("-o", output, $"{_directory}/main.o", "-lz", "-L", libraries, "-lc", "-lgcc_eh", "/x/self-contained/crt1.o", "-Wl,--gc-sections", "-lstdc++", "--lto");
        Assert.Equal((0, ""), (code, error));
        Assert.Equal(["compile", $"{_directory}/main.o", $"{libraries}/libz.a", $"{sysroot}/lib/libc++.a", $"{sysroot}/lib/libc++abi.a", "--lto", .. end], given);

        // (so rustc gives a command that is too long for the system)
        File.WriteAllText($"{_directory}/arguments", $"-o\n{output}\n{_directory.Replace("/", "\\/", StringComparison.Ordinal)}/main.o\n");
        (code, given, _) = Link($"@{_directory}/arguments");
        Assert.Equal((0, string.Join('\n', ["compile", $"{_directory}/main.o", .. end])), (code, string.Join('\n', given)));

        // (rustc gives a library this way whose members are all wanted, and one whose name is not made of lib and .a)
        (code, given, error) = Link(
            "-L", libraries, "-Wl,--whole-archive", "-lz", "-Wl,--no-whole-archive", "-Wl,--whole-archive,-Bstatic", "/x/liby.a", "-l:libz.a", "-Wl,-Bdynamic,--no-whole-archive",
            "-l", "z", "-Xlinker", "--whole-archive", "-lz", "/x/z.o", "-Xlinker", "--no-whole-archive", "-Xlinker", "-O1", "-o", output);
        Assert.Equal((0, ""), (code, error));
        string[] all = ["--whole-archive", $"{libraries}/libz.a"];
        Assert.Equal(["compile", .. all, "--whole-archive", "/x/liby.a", .. all, $"{libraries}/libz.a", .. all, "/x/z.o", .. end], given);

        // (what a native linker takes from a compiler may be libraries too)
        (code, given, error) = Link(
            "-L", libraries, "-Wl,--whole-archive,-lz,/x/liby.a,--no-whole-archive,/x/z.o,-z,now", "-Xlinker", "-lz",
            "-Wl,--push-state,--whole-archive", "-lz", "-Wl,--push-state,--no-whole-archive", "-lz", "-Wl,--pop-state", "-lz", "-Wl,--pop-state", "-lz", "-o", output);
        Assert.Equal((0, ""), (code, error));
        string[] one = [$"{libraries}/libz.a"];
        Assert.Equal(["compile", .. all, "--whole-archive", "/x/liby.a", "/x/z.o", .. one, .. all, .. one, .. all, .. one, .. end], given);

        // An option that would change the program is not left out silently
        foreach (var (option, arguments) in ((string, string[])[])
            [("-u", ["-u", "name"]), ("-T", ["-T", "script"]), ("--defsym=a=b", ["-Wl,--gc-sections,--defsym=a=b"]), ("-u", ["-Wl,-u,name"]), ("--wrap=name", ["-Xlinker", "--wrap=name"]), ("-l", ["-Wl,-l,z"])])
        {
            (code, _, error) = Link(["-o", output, .. arguments]);
            Assert.Equal((1, $"rilica-cc.sh does not support the linker option {option}\n"), (code, error));
        }

        (code, _, error) = Link("-o", output, "-lnothing");
        Assert.Equal((1, "There is no library for -lnothing\n"), (code, error));
        File.Delete($"{sysroot}/lib/libc++.a");
        (code, _, error) = Link("-o", output, "-lc++");
        Assert.Equal((1, $"There is no library of C++ in {sysroot}: eng/libcxx/build.sh adds it\n"), (code, error));
    }

    /// <summary>What it writes is what it writes natively.</summary>
    [Fact]
    public void APanicUnwindsAProgram()
    {
        SkipWithoutRust();
        Assert.SkipWhen(OperatingSystem.IsWindows(), "eng/rust/rilica-cc.sh is a script of the shell.");
        const string Source =
            """
            use std::hint::black_box;
            use std::panic::{catch_unwind, panic_any, resume_unwind, set_hook, take_hook, AssertUnwindSafe};
            use std::sync::{Arc, Mutex};

            struct Guard(&'static str);
            impl Drop for Guard {
                fn drop(&mut self) {
                    println!("  drop {}{}", self.0, if std::thread::panicking() { " in a panic" } else { "" });
                }
            }

            #[inline(never)]
            fn fails(kind: u32) -> u32 {
                let _guard = Guard("fails");
                match kind {
                    1 => panic!("a message, {kind}"),
                    2 => panic_any(42i32),
                    3 => Vec::<u32>::new()[kind as usize],
                    4 => "x".parse::<u32>().unwrap(),
                    _ => kind + 1,
                }
            }

            #[inline(never)]
            fn middle(kind: u32) -> u32 {
                let _guard = Guard("middle");
                let kept = String::from("kept");
                fails(kind) + kept.len() as u32
            }

            fn depth(n: u32) -> u32 {
                let kept = Box::new(n);
                if n == 0 { panic!("deep") } else { depth(n - 1) + *kept }
            }

            extern "C" fn of_c(kind: u32) -> u32 { fails(kind) }

            fn main() {
                let own = take_hook();
                set_hook(Box::new(|info| {
                    let payload = info.payload();
                    println!("  hook: {}", payload.downcast_ref::<String>().map(|s| s.as_str()).or(payload.downcast_ref::<&str>().copied()).unwrap_or("(no text)"));
                }));
                for kind in 0..=4 {
                    match catch_unwind(|| middle(kind)) {
                        Ok(value) => println!("{kind}: {value}"),
                        Err(e) => println!("{kind}: {:?} {:?} {:?}", e.downcast_ref::<String>(), e.downcast_ref::<&str>(), e.downcast_ref::<i32>()),
                    }
                }

                let again = catch_unwind(|| {
                    let _guard = Guard("outer");
                    resume_unwind(catch_unwind(|| middle(2)).unwrap_err())
                });
                println!("again: {:?}", again.unwrap_err().downcast_ref::<i32>());
                println!("deep: {}", catch_unwind(|| depth(2000)).is_err());

                let shared = Arc::new(Mutex::new(1));
                let of_thread = shared.clone();
                let ended = std::thread::spawn(move || { let _lock = of_thread.lock().unwrap(); middle(1) }).join();
                println!("thread: {} {}", ended.is_err(), shared.is_poisoned());

                let mut seen = Vec::new();
                let sorted = catch_unwind(AssertUnwindSafe(|| [3, 1, 2].sort_by(|a, b| { seen.push((*a, *b)); if seen.len() == 2 { panic!("in a sort") } a.cmp(b) })));
                println!("sort: {} {}", sorted.is_err(), seen.len());

                // (what computes the root is of compiler_builtins, and so machine code)
                let (a, b) = (black_box(u128::MAX / 3), black_box(1u128 << 70));
                println!("{} {} {}", a / b, a % b, black_box(27f64).cbrt());

                set_hook(own);
                match std::env::args().nth(1).as_deref() {
                    Some("main") => { let _guard = Guard("main"); middle(1); }
                    Some("c") => { of_c(1); }
                    _ => println!("done"),
                }
            }
            """;
        const string Expected =
            """
              drop fails
              drop middle
            0: 5
              hook: a message, 1
              drop fails in a panic
              drop middle in a panic
            1: Some("a message, 1") None None
              hook: (no text)
              drop fails in a panic
              drop middle in a panic
            2: None None Some(42)
              hook: index out of bounds: the len is 0 but the index is 3
              drop fails in a panic
              drop middle in a panic
            3: Some("index out of bounds: the len is 0 but the index is 3") None None
              hook: called `Result::unwrap()` on an `Err` value: ParseIntError { kind: InvalidDigit }
              drop fails in a panic
              drop middle in a panic
            4: Some("called `Result::unwrap()` on an `Err` value: ParseIntError { kind: InvalidDigit }") None None
              hook: (no text)
              drop fails in a panic
              drop middle in a panic
              drop outer in a panic
            again: Some(42)
              hook: deep
            deep: true
              hook: a message, 1
              drop fails in a panic
              drop middle in a panic
            thread: true true
              hook: in a sort
            sort: true 2
            96076792050570581 393530540239137101141 3

            """;

        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        string program = Rust.Build(
            _directory, "panics", Source, isLibrary: false, [$"-Clinker={Script}"],
            ("RILICA", $"{dotnet} {typeof(CompileCommand).Assembly.Location}"), ("RILICA_MUSL_SYSROOT", MuslSysroot.Path!));

        Assert.Equal((0, Expected + "done\n", ""), Run(program));

        // One that nothing catches ends the program, and so does one that may not leave a function (and nothing is destroyed on the way there)
        var (code, output, error) = Run(program, "main");
        Assert.Equal((101, Expected + "  drop fails in a panic\n  drop middle in a panic\n  drop main in a panic\n"), (code, output));
        Assert.Contains("a message, 1\n", error, StringComparison.Ordinal);
        (code, output, error) = Run(program, "c");
        Assert.Equal((134, Expected + "  drop fails in a panic\n"), (code, output));
        Assert.Contains("panic in a function that cannot unwind", error, StringComparison.Ordinal);
    }

    [Fact]
    public unsafe void ALibraryIsCalled()
    {
        SkipWithoutRust();
        const string Source =
            """
            use std::panic::{catch_unwind, set_hook, AssertUnwindSafe};
            use std::sync::Mutex;

            static STATE: Mutex<Vec<i32>> = Mutex::new(Vec::new());

            struct Adds(i32);
            impl Drop for Adds { fn drop(&mut self) { STATE.lock().unwrap_or_else(|e| e.into_inner()).push(self.0) } }

            #[no_mangle] pub extern "C" fn quiet() { set_hook(Box::new(|_| {})) }

            #[no_mangle] pub extern "C" fn caught(kind: i32) -> i32 {
                catch_unwind(|| { let _adds = Adds(kind); if kind > 0 { panic!("{kind}") } else { 7 } }).unwrap_or(-1)
            }

            #[no_mangle] pub extern "C-unwind" fn fails(kind: i32) -> i32 { let _adds = Adds(kind); if kind > 0 { panic!("{kind}") } else { 8 } }

            #[no_mangle] pub extern "C" fn calls(f: extern "C-unwind" fn(i32) -> i32, value: i32) -> i32 {
                let _adds = Adds(100);
                match catch_unwind(AssertUnwindSafe(|| f(value))) { Ok(value) => value, Err(e) => -e.downcast_ref::<String>().unwrap().parse::<i32>().unwrap() }
            }

            #[no_mangle] pub extern "C" fn sum() -> i32 { STATE.lock().unwrap().iter().sum() }
            """;

        string library = Rust.Build(_directory, "failing", Source, isLibrary: true, []);
        string assembly = Path.Combine(_directory, "Failing.dll");
        string[] exports = ["quiet", "caught", "fails", "calls", "sum"];
        int code = (int)typeof(CompileCommand).Assembly.EntryPoint!.Invoke(
            null,
            [
                (string[])[
                    "compile", library, MuslSysroot.PathOf("crt1-reactor.o"), MuslSysroot.PathOf("libc.a"), "-o", assembly, "--address-model", "host",
                    "--import", $"env={typeof(SyscallImports).FullName},Rilica.LinuxSyscalls", "--start", $"{typeof(LibraryStart).FullName},Rilica.LinuxSyscalls",
                    "--reference", typeof(SyscallImports).Assembly.Location, .. exports.SelectMany(static name => (string[])["--export", name]),
                ],
            ])!;
        Assert.Equal(0, code);

        var context = new AssemblyLoadContext("rust", isCollectible: true);
        try
        {
            var failing = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(assembly)));
            object? Call(string name, params object[] arguments) => failing.GetType("Failing.Exports")!.GetMethod(name)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, arguments, null);
            Call("quiet");
            Assert.Equal((7, -1, 8), (Call("caught", 0), Call("caught", 1), Call("fails", 0)));

            // A pointer to a function of the library's own, whose panic comes out of the call, and one to a method of C#'s
            object own = failing.GetType("Failing.FunctionPointers")!.GetMethod("fails")!.Invoke(null, null)!;
            Assert.Equal((8, -20), (Call("calls", own, 0), Call("calls", own, 20)));
            object back = failing.GetType("Failing.Callbacks")!.GetMethod("Create", [typeof(delegate*<int, int>)])!.Invoke(null, [(nint)(delegate*<int, int>)&Throws])!;
            Assert.Throws<TimeZoneNotFoundException>(() => Call("calls", back, 300));

            // (what is destroyed by a panic is, and not by an exception that is no panic)
            Assert.Equal(1 + 100 + 100 + 20, Call("sum"));

            // Who catches a panic outside of Rust ends the program, which is a rule of Rust's
            Assert.Equal(134, Assert.Throws<LinuxExitException>(() => Call("fails", 1)).ExitCode);
        }
        finally
        {
            context.Unload();
        }
    }

    private static int Throws(int value) => throw new TimeZoneNotFoundException();
}
