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
