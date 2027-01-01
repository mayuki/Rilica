# Rilica

Rilica compiles C, C++, and Rust programs and libraries to .NET assemblies: executables that `dotnet` runs, and class
libraries that C# calls without P/Invoke. The same DLL runs on Linux, Windows, and macOS, without native binaries.
Rilica links and compiles the LLVM IR that clang and rustc write for Arm64 Linux with musl.

> Rilica is experimental. Its options and APIs may change between versions.

## Requirements

The tool runs on x64 Linux with glibc 2.38 or later, such as Ubuntu 24.04 and Debian 13, on macOS 15 or later on Apple
silicon, and on x64 Windows. What it compiles runs on Linux, Windows, and macOS with .NET 10 or later.

- The .NET 10 SDK or later
- clang 18 to 22. Linux: `apt-get install clang`. macOS: `brew install llvm@22`. Windows:
  `winget install LLVM.LLVM --version 22.1.8`, and add `C:\Program Files\LLVM\bin` to `PATH`
- On Linux, libraries for LLVM: `apt-get install libz3-4 libxml2 libedit2`, or `apt-get install libllvm22` on systems
  without `libxml2.so.2`, such as Ubuntu 26.04

The commands that build existing projects (`rilica cc`, `c++`, `make`, `env`, `cargo`, and `strip`) need Linux or macOS.
On Windows, use them in WSL.

The C library (musl) and the C++ standard library (LLVM's libc++) come with the tool.

```sh
dotnet tool install --global Rilica --prerelease
```

## Compile a C program

On Linux and macOS, `rilica cc` takes the options of clang, and `rilica c++` does the same for C++:

```sh
rilica cc -O2 hello.c -o hello
./hello world              # or: dotnet hello.dll world
```

`rilica make` builds a project with its own Makefile, such as Lua in its source directory:

```sh
rilica make -j4
src/lua -e 'print("Hello from " .. _VERSION)'
```

On Windows, compile with clang and link with `rilica compile`:

```powershell
$sysroot = rilica sysroot
clang --target=aarch64-unknown-linux-musl "--sysroot=$sysroot" -flto=full -O2 -c hello.c
rilica compile hello.o "$sysroot/lib/crt1.o" "$sysroot/lib/libc.a" --executable -o hello.dll
dotnet hello.dll world
```

## Compile a Rust program

`rilica cargo` builds Rust programs on Linux and macOS with Rust 1.98 or older
([details](https://github.com/mayuki/Rilica/blob/main/docs/usage.md#rust-programs)). In the crate's directory:

```sh
rustup toolchain install 1.98.0 --component rust-src
rilica cargo +1.98.0 run --release
```

For a program `my-tool`, this makes `target/aarch64-unknown-linux-musl/release/MyTool.dll`.

## Run a program inside a .NET application

The DLL of a program also contains a class with the name of the DLL in PascalCase (`MyTool` for `my-tool.dll`), which
runs the program in your process. Add a reference to `hello.dll` and the package
[Rilica.LinuxSyscalls](https://www.nuget.org/packages/Rilica.LinuxSyscalls):

```sh
dotnet add package Rilica.LinuxSyscalls --prerelease
```

```csharp
int exitCode = await Hello.RunAsync(["world"]);
```

## Call a C library from C#

Name a header, and the functions that it declares become public, with the types of C. In the source directory of zlib on
Linux or macOS ([on Windows](https://github.com/mayuki/Rilica/tree/main/samples/ZlibFromCSharp)):

```sh
rilica env ./configure --static
rilica env make libz.a
rilica library libz.a --header zlib.h -o Zlib.dll
```

```csharp
using static Zlib.Exports;

unsafe
{
    fixed (byte* text = "Hello"u8)
    {
        Console.WriteLine(crc32(0, text, 5)); // 4157704578
    }
}
```

The project needs a reference to `Zlib.dll` and `AllowUnsafeBlocks`
([project settings](https://github.com/mayuki/Rilica/blob/main/docs/usage.md#calling-libraries-from-c)).

## Documentation

- [Usage](https://github.com/mayuki/Rilica/blob/main/docs/usage.md)
- [What is supported and what is not](https://github.com/mayuki/Rilica/blob/main/docs/support-status.md)
- [Source code and issues](https://github.com/mayuki/Rilica)

Rilica is licensed under the MIT License. The packages of the systems (`Rilica.linux-x64`, `Rilica.osx-arm64`,
`Rilica.win-x64`) also contain LLVM, LLVMSharp, parts of .NET, musl, libc++, and on macOS Zstandard, with their licenses:
[THIRD-PARTY-NOTICES.md](https://github.com/mayuki/Rilica/blob/main/THIRD-PARTY-NOTICES.md).
