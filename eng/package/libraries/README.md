# Rilica.LinuxSyscalls and Rilica.Runtime

[Rilica](https://www.nuget.org/packages/Rilica) compiles C and C++ programs for Arm64 Linux to .NET assemblies. These
two libraries let such an assembly run inside your .NET application, on Linux, Windows, and macOS with .NET 10 or
later:

- **`Rilica.LinuxSyscalls`** does what Linux does for the program: files, standard streams, sockets, threads, and
  signals. It has the types with which your application starts the program.
- **`Rilica.Runtime`** has the memory and the operations that compiled code needs. `Rilica.LinuxSyscalls` depends on it,
  so you do not need to add it yourself. If you do, use the same version of both.

> Rilica is experimental. Its APIs may change between versions.

## Run a compiled program in your application

Add the package, and a reference to the assembly of the program:

```sh
dotnet add package Rilica.LinuxSyscalls --prerelease
```

```xml
<ItemGroup>
  <Reference Include="path/to/Tools.App.dll" />
</ItemGroup>
```

Use the same version of the package as of the Rilica that compiled the program, or a newer one. While Rilica is
experimental, a newer one may need the program to be compiled again.

```csharp
using Rilica.LinuxSyscalls;

using var output = new MemoryStream();
int exitCode = await Tools.App.RunAsync(new ProgramOptions
{
    Arguments = ["--version"],
    StandardOutput = output,
});
```

The class has the name of the assembly in PascalCase (`MyTool` for `my-tool.dll`), or the one that `--hosted` names.
[In-process hosted programs](https://github.com/mayuki/Rilica/blob/main/docs/usage.md#in-process-hosted-programs---hosted)
describes the options: streams, cancellation, file systems, and networks.

> **Safety:** the program is not in a sandbox. It has the rights of your process, and a memory fault in it affects your
> application as in native code.

## Distribute a compiled program as a NuGet package

Put the assembly of the program into the package, and depend on `Rilica.LinuxSyscalls` instead of adding its DLL.
Applications that use several such packages then get one version, the newest that any of them needs. The license notices
of [what the assembly contains](https://github.com/mayuki/Rilica#license) also belong in the package.

## When you do not need these packages

- A program that `dotnet` starts by itself (`dotnet app.dll`) contains what it needs.
- So does a library for C# that `rilica library` makes.

Rilica is licensed under the MIT License. [Source code and issues](https://github.com/mayuki/Rilica)
