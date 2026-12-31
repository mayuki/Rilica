# Rilica

Rilica links and compiles LLVM IR to .NET assemblies. It turns C programs and libraries, built by clang for Arm64 Linux
with musl, into .NET executables and class libraries: no native binaries, no P/Invoke, and one DLL for Linux, Windows,
and macOS.

> Rilica is experimental. Its options and APIs may change between versions.

## Requirements

The tool runs on x64 Linux with glibc 2.38 or later, such as Ubuntu 24.04 and Debian 13. What it compiles runs wherever
.NET 10 or later does.

- The .NET 10 SDK or later
- clang 18 to 22
- Libraries for LLVM: `apt-get install libz3-4 libxml2 libedit2`, or `apt-get install libllvm22` on systems without
  `libxml2.so.2`, such as Ubuntu 26.04

The C library (musl) comes with the tool.

```sh
dotnet tool install --global Rilica --prerelease
```

## Compile a C program

`rilica cc` takes the options of clang, and `rilica make` builds a project with its own Makefile:

```sh
rilica cc -O2 hello.c -o hello
./hello world              # or: dotnet hello.dll world
```

## Call a C library from C#

Name a header, and the functions that it declares become public, with the types of C. In the source directory of zlib:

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
        Console.WriteLine(crc32(0, text, 5));
    }
}
```

The project needs a reference to `Zlib.dll` and `AllowUnsafeBlocks`.

## Documentation

- [Usage](https://github.com/mayuki/Rilica/blob/main/docs/usage.md)
- [What is supported and what is not](https://github.com/mayuki/Rilica/blob/main/docs/support-status.md)
- [Source code and issues](https://github.com/mayuki/Rilica)

Rilica is licensed under the MIT License. The licenses of what the package contains besides (LLVM, LLVMSharp, .NET, and
musl) are in the package: see `THIRD-PARTY-NOTICES.md`.
