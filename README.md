# Rilica

Rilica compiles LLVM IR to CIL (.NET IL). It is a toolkit of a linker and a compiler: C is compiled by clang to
LLVM bitcode, `rilica` links the bitcode by a linker script and compiles the linked program to a .NET assembly, with
nothing in between.

It is made so that [Rulidot](https://github.com/mayuki/Rulidot)'s kernel, Linux built for the `arch/wasm` port of
[unkernel](https://github.com/pithings/unkernel), can be compiled to CIL from the C compiler's own intermediate
form instead of from WebAssembly. [docs/kernel-direct-cil.md](docs/kernel-direct-cil.md) is the study it started
from.

## Status

- The UP kernel that Rulidot uses (Linux 7.3.8, unkernel's patch series and Rulidot's patches) builds through
  Kbuild with Rilica as its linker, and compiles to an assembly: 1,159 modules, 23,412 functions, in about 7 seconds
  after the C files are compiled. The SMP kernel builds and compiles the same way. Neither needs a change of the
  kernel's sources.
- Both kernels boot on the sample host ([samples/KernelBoot](samples/KernelBoot)) until they start their first
  process: the banner, every initcall, the tasks and the switches between them, an initramfs unpacked and `/init`
  loaded. The SMP kernel runs there on several CPUs, each an instance of the kernel's code on one memory.
- The assembly's shape is Rilica's own. The shape that Rulidot's host loads today (`Wasm.State`, `Wasm.Binding`, a
  description of the image) is the next step: see [docs/kernel.md](docs/kernel.md).

## How it is used

```sh
# C to bitcode, for the target the toolkit compiles
clang --target=wasm64-unknown-unknown -O2 -ffreestanding -nostdlib -c -emit-llvm program.c -o program.bc

# Link and compile to an assembly
rilica compile program.bc --export-all -o Program.dll

# What a program's IR is made of
rilica inspect program.bc
```

A host loads the assembly, gives it a memory and calls what it exports:

```csharp
using var memory = LinearMemory.Allocate(64 << 20);
Program.Module.Initialize(memory);
int result = Program.Exports.add(2, 3);
```

For a kernel, see [docs/kernel.md](docs/kernel.md).

## What is in it

| Project | |
|---|---|
| `Rilica.IR` | The model of LLVM IR that the linker and the compiler work on |
| `Rilica.Llvm` | Reads bitcode into that model (libLLVM, through LLVMSharp) |
| `Rilica.Wasm` | Reads the objects that clang's assembler makes of a kernel port's few files of assembly |
| `Rilica.Linker` | Symbols, linker scripts, the layout of data, the image of the initial memory |
| `Rilica.Compiler` | IR to CIL, written with System.Reflection.Metadata |
| `Rilica.Runtime` | The memory, the function table and the helpers that generated code calls |
| `Rilica.Cli` | The `rilica` command: `compile`, `inspect`, `ld` (the linker as Kbuild calls it), `nm` |

[docs/design.md](docs/design.md) says how each works and why.

## Building

```sh
dotnet build
dotnet test
```

It needs the .NET 10 SDK or later. The tests compile C with the host's clang (`clang` on PATH, or `RILICA_CLANG`),
which must have the WebAssembly target. On Linux, the libLLVM of NuGet needs `libz3.so.4` (`apt-get install libz3-4`).

The tool can be compiled ahead of time:

```sh
dotnet publish src/Rilica.Cli -c Release -r linux-x64 -p:PublishAot=true
```
