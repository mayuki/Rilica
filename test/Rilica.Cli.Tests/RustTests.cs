using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Rilica.Cli.Tests.Toolchain;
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

    private static (int ExitCode, string Output, string Error) Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        process.WaitForExit();
        return (process.ExitCode, output.Result, error.Result);
    }

    /// <summary>Runs <c>rilica cargo</c> for the crate of the test.</summary>
    /// <remarks>The toolchain has a directory that stays, since cargo compiles all anew for a linker with another path.</remarks>
    private static CommandLine.Result Cargo(CommandLine commandLine, string command, params string[] arguments)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rilica cargo needs Linux or macOS.");
        return commandLine.RilicaWith([("RILICA_HOME", Path.Combine(Rust.Output, "home"))], ["cargo", command, .. arguments, "--target-dir", Rust.Output]);
    }

    /// <summary>Without optimization, as <c>cargo test</c> is by default, with C for the program and for what makes its sources.</summary>
    [Fact]
    public void TestsOfACrateRun()
    {
        SkipWithoutRust();
        using var commandLine = new CommandLine();
        string[] offline = Rust.Write(
            commandLine.Directory, "with-tests",
            """
            extern "C" { fn word() -> i32; }

            /// The bytes of C's `long double`, which are of the target.
            ///
            /// ```
            /// assert_eq!(with_tests::digits(), 113);
            /// ```
            pub fn digits() -> i32 { unsafe { word() } }

            #[test]
            fn is_of_the_target() { assert_eq!((digits(), env!("HOST_DIGITS") != ""), (113, true)) }

            #[test]
            #[should_panic]
            fn fails() { assert_eq!(digits(), 0) }

            #[test]
            fn has_the_flags_of_its_configuration() { assert!(cfg!(all(part = "a b", not(other)))) }
            """,
            isLibrary: true,
            "[build-dependencies]\ncc = \"1\"\ndigits = { path = \"digits\" }");
        const string C = "#include <float.h>\nint word(void) { return LDBL_MANT_DIG; }\n", Build = "fn main() { cc::Build::new().file(\"word.c\").compile(\"word\"); ";
        File.WriteAllText(commandLine.At("word.c"), C);
        File.WriteAllText(commandLine.At("build.rs"), Build + "println!(\"cargo:rustc-env=HOST_DIGITS={}\", digits::digits()); }");
        Rust.Write(commandLine.At("digits"), "digits", "extern \"C\" { fn word() -> i32; } pub fn digits() -> i32 { unsafe { word() } }", isLibrary: true, "[build-dependencies]\ncc = \"1\"");
        File.WriteAllText(commandLine.At("digits/word.c"), C);
        File.WriteAllText(commandLine.At("digits/build.rs"), Build + "}");

        // (a program, whose own tests are linked as one of its name)
        File.WriteAllText(commandLine.At("src/main.rs"), "fn main() {}\n#[test]\nfn is_of_the_program() {}\n");

        // (one flag with a space, and a condition that does not hold)
        Directory.CreateDirectory(commandLine.At(".cargo"));
        File.WriteAllText(commandLine.At(".cargo/config.toml"), """
            [build]
            rustflags = ["--cfg", 'part="a b"']
            [target.'cfg(windows)']
            rustflags = ["--cfg", "other"]
            """);

        string output = Cargo(commandLine, "test", offline).Succeeded().Output;
        Assert.Contains("test is_of_the_target ... ok", output);
        Assert.Contains("test fails - should panic ... ok", output);
        Assert.Contains("test is_of_the_program ... ok", output);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Rust.PathOf("with-tests", isLibrary: false))!, "../debug/WithTests.dll")));
        Assert.Contains("test has_the_flags_of_its_configuration ... ok", output);
        Assert.Contains("test src/lib.rs - digits (line 5) ... ok", output);
    }

    /// <summary>They are linked as programs of their program's name, here without the library that tells them from it.</summary>
    [Fact]
    public void TestsOptimizedAsAWholeLeaveTheirProgramAlone()
    {
        SkipWithoutRust();
        using var commandLine = new CommandLine();
        string[] arguments =
            ["--release", .. Rust.Write(commandLine.Directory, "is-whole", "fn main() { println!(\"the program\") }\n#[test]\nfn is_of_the_program() {}\n", isLibrary: false, "[profile.release]\nlto = \"fat\"")];
        Cargo(commandLine, "build", arguments).Succeeded();
        Assert.Contains("test is_of_the_program ... ok", Cargo(commandLine, "test", arguments).Succeeded().Output);
        Assert.Equal((0, "the program\n", ""), Run("dotnet", Path.Combine(Path.GetDirectoryName(Rust.PathOf("is-whole", isLibrary: false))!, "IsWhole.dll")));
    }

    /// <summary>What it writes is what it writes natively.</summary>
    [Fact]
    public void APanicUnwindsAProgram()
    {
        SkipWithoutRust();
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

        using var commandLine = new CommandLine();
        Cargo(commandLine, "build", ["--release", .. Rust.Write(commandLine.Directory, "panics", Source, isLibrary: false)]).Succeeded();
        string program = Rust.PathOf("panics", isLibrary: false);

        Assert.Equal((0, Expected + "done\n", ""), Run(program));
        Assert.Equal("Panics", AssemblyName.GetAssemblyName(Path.Combine(Path.GetDirectoryName(program)!, "Panics.dll")).Name);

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
