<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# C types in the exports (`Rilica.Compiler/Types`)

*Part of the [Rilica design documentation](../design.md).*

LLVM IR does not contain the types that a C header declares: every pointer is `ptr`, integers have no sign, and
parameters have no names. The exports of a library are therefore `int compress2(void*, void*, void*, long, int)`
unless the compiler is told more. A *type description* tells it: with `CompilerOptions.Types`
(`rilica compile --types`), the same export is
`int compress2(byte* dest, ulong* destLen, byte* source, ulong sourceLen, int level)`, and the structures and
enumerations of the header are types of the assembly.

- **The compiler does not know C.** It reads only the description, which contains facts: names, types, sizes, and
  offsets. Rilica cannot create a description from headers yet, so it is written by hand.
- **Only for libraries that C# calls:** AArch64 Linux, `--address-model host`, and static state. A linear-memory
  program has no pointers that C# could use, and a hosted or standalone program is started instead of called.

## The type description

A JSON file with this content (comments and trailing commas are allowed):

```json
{
  "schema": 1,
  "target": "aarch64-unknown-linux-musl",
  "abi": { "pointer": 8, "long": 8, "charIsSigned": false },
  "functions": {
    "inflate": {
      "returns": "i32",
      "parameters": [{ "name": "strm", "type": "z_stream*", "c": "z_streamp" }, { "name": "flush", "type": "i32" }]
    },
    "gzprintf": { "returns": "i32", "parameters": [{ "name": "file", "type": "gzFile_s*" }, { "name": "format", "type": "u8*" }], "variadic": true }
  },
  "variables": { "verbose": "i32" },
  "types": {
    "z_stream": {
      "kind": "struct", "tag": "z_stream_s", "typedef": "z_stream", "size": 112, "align": 8,
      "fields": [{ "name": "next_in", "offset": 0, "type": "u8*" }, { "name": "avail_in", "offset": 8, "type": "u32" }]
    },
    "header": {
      "kind": "struct", "tag": "header", "size": 24, "align": 8,
      "fields": [{ "name": "name", "offset": 8, "type": "u8[16]" }], "omitted": { "flags": "a bit-field" }
    },
    "gzFile_s": { "kind": "opaque" },
    "shape_kind": { "kind": "enum", "type": "u32", "members": { "SHAPE_CIRCLE": 0, "SHAPE_SQUARE": 1 } }
  },
  "constants": { "Z_DATA_ERROR": { "type": "i32", "value": -3 } },
  "skipped": { "wide_add": "long double" }
}
```

| Item | Content |
|---|---|
| `schema` | The version of the format. Any other number is an error |
| `target` | The triple. It has to name the target of the program |
| `abi` | Facts about the target. `pointer` has to be 8 |
| `source` | How the description was made. The compiler ignores it |
| `functions` | By symbol name. `c` is the type as the header writes it, for messages |
| `variables` | By symbol name |
| `types` | By name. `kind` is `struct`, `union`, `enum`, or `opaque` (declared but not defined). `tag` and `typedef` are the names in C. `omitted` names fields that cannot be described, with the reason: the size and the other offsets are correct without them |
| `constants` | `type` is `i32`, `u32`, `i64`, `u64`, `f64`, or `string` |
| `skipped` | Functions whose types cannot be described, with the reason |

`schema`, `target`, and `abi` (with all three items) are required. So are `returns` and `parameters` of a function,
`name` and `type` of a parameter, and everything that the example shows for a type except `tag`, `typedef`, and
`omitted`.

**A type** is `void`, `bool`, `i8`, `u8`, `i16`, `u16`, `i32`, `u32`, `i64`, `u64`, `f32`, `f64`, `func` (a function,
only as `func*`), or a name from `types`, followed by any number of `*` and `[N]`. Arrays of arrays are written from
the inside: `int m[3][4]` is `i32[4][3]`. `void` is only a result or the target of a pointer, and arrays are only
fields, variables, and targets of pointers. `const`, `volatile`, and `restrict` are left out: a type that contains
them is an error.

**Everything is checked before the program is compiled** (`TypeDescription.Read` and `Check`), because the file may
have been written by hand and a mistake would otherwise appear as a `TypeLoadException` in the user's program. Unknown
items are errors. So are unknown type names, names that C cannot have, fields outside their structure, a size that is
not a multiple of the alignment, enumerators outside the range of their type, structures that contain themselves, and
arrays without elements (omit such a field: the runtime does not load an `InlineArray` of length 0). Fields have to end
within the first 128 MiB (minus 8 bytes) of a structure, because the runtime does not load others.

## The types in the assembly

Structures, unions, and enumerations are defined directly in the library's namespace under their C names
(`Zlib.z_stream`), so `using Zlib;` is enough to write them as in C.

| C | C# |
|---|---|
| `char`, `unsigned char` | `byte` (a plain `char` is unsigned on AArch64) |
| `signed char`, `short`, `int`, `long` | `sbyte`, `short`, `int`, `long` |
| Unsigned integers | `ushort`, `uint`, `ulong`. `size_t` is `ulong` and not `nuint`: the compiled code always reads 64 bits |
| `float`, `double` | `float`, `double` |
| `_Bool` | `bool` |
| Pointers | Pointers to the type |
| Function pointers | `void*` |
| Structures and unions | A structure with the same size, fields, and offsets |
| A type without definition | An empty structure, so that C# distinguishes pointers to different types |
| Enumerations | An `enum` with the same members and the integer type that the description gives |
| Arrays in structures and behind pointers, `T[N]` | `InlineArray<N>_<element>`, a structure with `[InlineArray(N)]`. A pointer to an array whose elements have no size, or that is larger than 128 MiB, is `void*` |
| Constants | `const` fields of the class `Constants` |

- **Structures have an explicit layout** with the size that the description gives. The runtime does not compute any
  layout, because nothing guarantees that it follows C's rules for `packed`, `aligned`, and bit-fields. The packing
  size is the alignment in C, at most 128: with the default, the runtime would round a packed structure of 9 bytes up
  to 16.
- **Fields that cannot be described are missing:** bit-fields, arrays without a fixed size at the end of a structure,
  and fields of types such as `long double`. The size of the structure and the other offsets are still those of C. A
  structure that C# creates passes zeros in their place.
- **Arrays are `InlineArray` structures** because C# reads their elements without unsafe code (`image.message[0]`,
  `Span<byte> text = image.message`), and the elements can be structures, enumerations, and other arrays. A `fixed`
  buffer can contain only primitive types. C# allows no index on an array of pointers (error CS0306); a cast gives
  access: `((void**)&handle.reserved)[0]`. These structures are the exception to the explicit layout: the attribute
  does not allow a layout or a size.
- **Alignments above 8 are not guaranteed** for local variables and arrays of C#. The size and offsets are correct,
  but memory for such a type has to come from `NativeMemory.AlignedAlloc`.
- **Constants are in a separate class**, so `using static Zlib.Constants;` makes `Z_OK` available without the
  functions.
- **The hash of the description** is in the attribute `AssemblyMetadata("Rilica.Types", "sha256:…")`. It covers the
  description as `TypeDescription.ToJson` writes it, without `source`, so it does not reveal paths or options of the
  build. The same hash means the same description. Different hashes do not prove different types: the hash also covers
  the order of the entries and texts such as `c` and `skipped`.
- **A name that the compiler uses gets a `_` at the end** (`Exports_`). The compiler's own names are listed in
  `ModuleCompiler.IsNameOfCompiler`. `F0` and `Frame64` are known only by their form, because these types are created
  while functions are compiled.

## The exports

A described export has only the typed method. With an additional untyped overload, C# would reject calls such as
`compress2(to, &length, from, 3, 5)` as ambiguous: the pointers fit the typed method better, and the constant `3` fits
`long` better than `ulong`. Exports that the description does not contain, or that `CompilerOptions.Untyped` names,
keep the types of the IR, and so do functions that take or return a structure by value. Functions that are described
but not exported are ignored.

- **Parameters have the names of the header.** The area of variable arguments is the last parameter,
  `void* arguments`.
- **`bool` arguments are normalized:** any non-zero byte is `true` in .NET, but only 1 is in C.
- **Results are converted to their size.** The IR leaves the upper bits of a `char` or `short` result undefined.
- **An exported variable** is a method that returns a pointer to its type: `int* verbose()`. For an array, it points
  to the first element, as the name of the array does in C: `byte** names()` for `const char *names[10]`.

## The comparison with the program

The description may not match the program, for example because it was written from a header with other macros. The
compiler therefore compares each described export with the function or variable in the IR, and stops at a difference:

```text
the header and the compiled code disagree about 'compress2':
  parameter 4 'sourceLen' is 'uLong' (u64) in zlib.types.json, and i32 in the program
```

| Compared | Not visible in the IR |
|---|---|
| Number of parameters, and whether there are variable arguments | What a pointer points to |
| Width of integers and floating-point numbers | Sign of integers |
| Pointer, integer, or floating point | Layout of structures |
| Size of variables | Everything else about variables |

An alias is compared with the function that it names. If none of the exported functions is in the description, that is
an error too: the header belongs to another library, or its declarations depend on a macro.
