# Third-party notices

Rilica is under the [MIT License](LICENSE). It has the following of others, under the terms given here.

## musl

`eng/musl/musl-1.2.6.tar.gz` is the unmodified [musl 1.2.6 source release](https://musl.libc.org/releases/musl-1.2.6.tar.gz).
musl is licensed under the [MIT License](eng/musl/COPYRIGHT). The archive includes the full upstream `COPYRIGHT`
file with contributor credits and additional notices. The build copies it to the root of the musl sysroot.

## Arm's description of the A64 instruction set

`src/Rilica.AArch64/A64Encodings.g.cs`, and with it the assembly `Rilica.AArch64`, is derived from Arm's Architecture
Machine Readable Specification (`AARCHMRS_OPENSOURCE_A_profile_FAT-2026-12`), which Arm provides under the BSD
3-Clause License:

```text
Copyright 2010-2026 Arm Limited or its affiliates.

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products
   derived from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF
THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## What the NuGet tool contains

The packages `Rilica.linux-x64`, `Rilica.osx-arm64`, and `Rilica.win-x64` ([eng/package](eng/package/pack.sh)) also
contain the following. The license files are in the directory `licenses` beside the tool, except those of musl and
libc++, which are in `sysroot/aarch64-linux-musl`.

- **LLVM** (`libLLVM.so`, `libLLVM.dylib`, `LLVM-C.dll`): Apache License 2.0 with LLVM exceptions, `licenses/libLLVM`.
  `libLLVM.dylib` is from Homebrew's package `llvm`, which patches LLVM. Its paths to other libraries are changed.
- **LLVMSharp** (`libLLVMSharp.so`, `libLLVMSharp.dll`, and compiled into `rilica`): MIT License,
  `licenses/libLLVMSharp`.
- **Z3** (`libz3.*.dylib`, only for macOS, from Homebrew's package `z3`): MIT License, `licenses/z3`.
- **Zstandard** (`libzstd.1.dylib`, only for macOS, from Homebrew's package `zstd`): BSD 3-Clause License,
  `licenses/zstd/LICENSE`. Parts of it are under the MIT License and the BSD 2-Clause License: `licenses/zstd/NOTICES`.
- **musl** (bitcode and headers): MIT License, `COPYRIGHT`. Parts of it, such as its regular expressions and
  mathematical functions, are under the BSD licenses, the ISC License, and similar terms: `NOTICES.musl`.
- **libc++ and libc++abi** (bitcode and headers): Apache License 2.0 with LLVM exceptions, `LICENSE.libcxx`.
  `libc++.a` contains Ryu under the Boost Software License below. Four headers in `include/c++/v1/__format` contain
  tables made from the Unicode Character Database, with its license (`Unicode-DFS-2016`).
- **.NET's runtime and libraries**, `Microsoft.Extensions.Logging`, and `System.CommandLine` (compiled into `rilica`):
  the MIT License below. Their own third-party notices are in `licenses/dotnet`.

`libxml2.so.16` in `Rilica.linux-x64` is not libxml2, but a stand-in that is part of Rilica
(`src/Rilica.Llvm/libxml2.c`).

```text
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

```text
Copyright 2018 Ulf Adams
Copyright (c) Microsoft Corporation. All rights reserved.

Boost Software License - Version 1.0 - August 17th, 2003

Permission is hereby granted, free of charge, to any person or organization obtaining a copy of the software and
accompanying documentation covered by this license (the "Software") to use, reproduce, display, distribute, execute, and
transmit the Software, and to prepare derivative works of the Software, and to permit third-parties to whom the Software
is furnished to do so, all subject to the following:

The copyright notices in the Software and this entire statement, including the above license grant, this restriction and
the following disclaimer, must be included in all copies of the Software, in whole or in part, and all derivative works
of the Software, unless such copies or derivative works are solely in the form of machine-executable object code
generated by a source language processor.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE, TITLE AND NON-INFRINGEMENT. IN NO EVENT SHALL THE
COPYRIGHT HOLDERS OR ANYONE DISTRIBUTING THE SOFTWARE BE LIABLE FOR ANY DAMAGES OR OTHER LIABILITY, WHETHER IN CONTRACT,
TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```
