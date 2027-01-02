<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# C types in the exports (`Rilica.Compiler/Types`, `Rilica.Cli/Toolchain/Types`)

*Part of the [Rilica design documentation](../design.md).*

LLVM IR does not contain the types that a C header declares: every pointer is `ptr`, integers have no sign, and
parameters have no names. The exports of a library are therefore `int compress2(void*, void*, void*, long, int)`
unless the compiler is told more. A *type description* tells it: with `CompilerOptions.Types`
(`rilica compile --types`), the same export is
`int compress2(byte* dest, ulong* destLen, byte* source, ulong sourceLen, int level)`, the structures, enumerations,
and types of functions of the header are types of the assembly, and its macros are constants.

- **The compiler does not know C.** It reads only the description, which contains facts: names, types, sizes, and
  offsets. How they were obtained does not matter to it, so its tests need no headers, and a description can be
  corrected or written by hand.
- **clang reads the headers** ([Reading the headers](#reading-the-headers)): for `rilica types`, or as part of a link
  by `rilica library --header` and `rilica ld.lld --rilica-header` ([usage](../usage.md#types-from-c-headers)).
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
    "gzprintf": {
      "returns": "i32",
      "parameters": [{ "name": "file", "type": "gzFile_s*" }, { "name": "format", "type": "u8*" }],
      "variadic": true
    }
  },
  "variables": { "verbose": "i32" },
  "types": {
    "z_stream": {
      "kind": "struct", "tag": "z_stream_s", "typedef": "z_stream", "size": 112, "align": 8,
      "fields": [
        { "name": "next_in", "offset": 0, "type": "u8*" }, { "name": "avail_in", "offset": 8, "type": "u32" },
        { "name": "zalloc", "offset": 64, "type": "alloc_func*" }
      ]
    },
    "header": {
      "kind": "struct", "tag": "header", "size": 24, "align": 8,
      "fields": [{ "name": "name", "offset": 8, "type": "u8[16]" }], "omitted": { "flags": "a bit-field" }
    },
    "gzFile_s": { "kind": "opaque" },
    "alloc_func": {
      "kind": "function", "typedef": "alloc_func", "returns": "void*", "parameters": ["void*", "u32", "u32"]
    },
    "log_func": { "kind": "function", "returns": "void", "parameters": ["u8*"], "variadic": true },
    "scale_func": { "kind": "function", "problem": "the result is long double" },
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
| `abi` | Facts about the target, from clang. `pointer` has to be 8 |
| `source` | How the description was made: `headers`, `flags`, the version of `clang`, and the hashes of the library's `files`. `library` marks a file that [a link writes and replaces](toolchain.md#the-files-of-a-library). The compiler ignores all of it |
| `functions` | By symbol name. `c` is the type as the header writes it, for messages |
| `variables` | By symbol name |
| `types` | By name. `kind` is `struct`, `union`, `enum`, `function`, or `opaque` (declared but not defined). `tag` and `typedef` are the names in C. `omitted` names fields that cannot be described, with the reason: the size and the other offsets are correct without them. A type of function that cannot be described has only the reason (`problem`) |
| `constants` | `type` is `i32`, `u32`, `i64`, `u64`, `f64`, or `string` |
| `skipped` | Functions whose types cannot be described, with the reason |

`schema`, `target`, and `abi` (with all three items) are required. So are `returns` and `parameters` of a function,
`name` and `type` of a parameter, and everything that the example shows for a type except `tag`, `typedef`, `omitted`,
and `variadic`.

**A type** is `void`, `bool`, `i8`, `u8`, `i16`, `u16`, `i32`, `u32`, `i64`, `u64`, `f32`, `f64`, or a name from
`types`, followed by any number of `*` and `[N]`. Arrays of arrays are written from the inside: `int m[3][4]` is
`i32[4][3]`. `void` is only a result or the target of a pointer, and arrays are only fields, variables, and targets of
pointers. `[]` is an array of unknown length, which only a variable can be (`extern const char version[];`). `const`,
`volatile`, and `restrict` are left out: a type that contains them is an error.

**A function pointer** is a pointer to a type of the kind `function`: `alloc_func*`. In C, a typedef can name the
function or a pointer to it (`typedef voidpf (*alloc_func)(…)`), but the name in `types` is always the function.

**Everything is checked before the program is compiled** (`TypeDescription.Read` and `Check`), because the file may
have been written by hand and a mistake would otherwise appear as a `TypeLoadException` in the user's program. Unknown
items are errors. So are unknown type names, names that C cannot have, fields outside their structure, a size that is
not a multiple of the alignment, enumerators outside the range of their type, structures that contain themselves, and
arrays without elements (omit such a field: the runtime does not load an `InlineArray` of length 0). Fields have to end
within the first 128 MiB (minus 8 bytes) of a structure, because the runtime does not load others.

## Reading the headers

`HeaderReader` starts clang with the target and the sysroot of the library, and gives it C that includes the headers.
Rilica contains no C parser and does not use libclang: the types come from clang's syntax tree as JSON
(`-ast-dump=json`), and clang computes every number. The questions are not compiled to code or run.

1. **The preprocessor** (`-E`) says which files belong to the library: the headers that are named, and every file that
   clang does not treat as a system header. A directory given with `-isystem` is therefore not part of the library.
2. **The first syntax tree** lists what these files declare. Functions that other files cannot call are ignored: those
   that are `static`, and those that are only `inline`.
3. **The second syntax tree** has questions after the headers. A type is asked for as
   `typedef __typeof__(function) rilica_probe_function_0;`, and a number as
   `enum { rilica_probe_size_0 = (sizeof(struct s)) };`. The layout of each structure is asked for in this way too:
   its size, its alignment, and the type and offset of each field.
4. **Further syntax trees** are only needed if an answer leads to types that were not known before, such as
   `struct timeval` of the C library or a structure without a name. They ask until nothing new appears. Types of
   functions need no questions: every syntax tree that leads to one contains all of it.
5. **One syntax tree has the values of [the macros](#macros).** It is made at the same time as the others.

- **In a build, the clang is the one that compiles:** the scripts of [the toolchain
  directory](toolchain.md#the-directory-of-a-toolchain) pass its path to `rilica ld.lld` (`--rilica-clang`). The other
  commands use the one that `ClangLocator` finds.
- **The options of the build are not used.** clang does not pass them on to the linker, and the ones that a build
  system repeats at the link differ from project to project. The user names those that matter (`--header-flag`).
  [The comparison](#the-comparison-with-the-program) finds mistakes that change the number or the size of parameters,
  and with `-g` those that change the fields of a structure.
- **Names are undefined before they are used in a question** (`#undef`), because they are names after preprocessing.
  musl, for example, has a field `sa_handler` and a macro of the same name. The same goes for the words of C in the
  questions, such as `char`.
- **Options for what clang writes are left out** (`-o`, `-MMD`, `-P`), because a user may pass the options of a build.
  With `-P`, for example, the preprocessor would not say which file a line is from.
- **The types of parameters as C has them** (`c` in the description) are those of the first declaration in the headers.
  The type of the function has others for functions that clang knows itself, such as `fread`, and they depend on the
  version of clang. Words such as `_Nonnull` are left out for the same reason: clang 22 adds them itself.
- **The syntax tree does not contain everything directly.** It does not state the value of an enumerator without an
  initializer, and it names a file only where it differs from the last one that was written, in the order of all
  locations. `ClangAst` describes what it relies on. This form of the output is not stable between versions of clang:
  the Linux workflow compares the descriptions of the headers in `test/Rilica.Cli.Tests/Toolchain/Headers` for each
  version from 18 to 23.
- **Memory:** a syntax tree of the headers of Mbed TLS or OpenSSL has about 30 MB. `rilica types` needs 280 MB for the
  former and 630 MB for the latter, which defines 10,000 macros. `-ast-dump-filter` would make the trees smaller, but it
  also removes the declarations of the structures. Only the values of the macros are asked for with it.
- **Descriptions are reproducible:** the same headers give the same bytes, except for `source`. Node numbers of clang
  and paths are not part of any name.

### Macros

The preprocessor also lists all definitions of macros (`-dD`). Those of the library's own files that still apply after
the last header are asked for in a separate run of clang, because most headers have macros that are not expressions, and
their errors must not affect the questions about the types. Each macro has two lines, for its value and its type:

```c
enum { rilica_probe_value_0 = (Z_OK) };
typedef __typeof__((Z_OK)) rilica_probe_type_0;
```

- **Not asked for** are macros with parameters, empty ones, names that C reserves (`_A`, `__a`), and those that use
  `__LINE__`, `__COUNTER__`, `__DATE__`, `_Pragma`, or `::`, also through other macros. In C, clang does not finish
  reading `(::name)`.
- **A macro can take the questions after it into its own** (`#define BEGIN {`). Macros whose brackets are not properly
  nested are therefore not asked for, and neither are those that use one. If a macro still does it (`#define BEGIN <%`),
  the values of all later macros are missing in the answer. The reader then leaves out the last macro that has one, and
  asks again.
- **clang has a limit of one minute and 512 MB of output** for the values, because it was never meant to read many of
  these texts as expressions. If it fails, a warning says so, and the headers have types but no macros. Nothing limits
  the memory that clang itself uses in this minute.
- **A macro with an error in one of its lines has no value,** even if clang gives one: it repairs `( 1` to 1. For a
  string or a floating-point number, an error in the line of the value alone is normal.
- **`#define ALL (1 << 64)` is not a constant.** C does not define a shift by all bits of a number or more, but clang
  gives it a value without a diagnostic.
- **An integer has the type that it has in C:** `int`, `unsigned`, `long`, or `unsigned long`. Smaller types become
  `int`, as in every expression of C. A value that was cast to an enumeration gets the smallest of these types that can
  hold it.
- **Strings and floating-point numbers are constants only as literals.** Strings of wide characters and those that are
  not valid UTF-8 are left out. A `float` literal becomes `f64` with the value that it has as a `float`.
- **`#define PARTS 1, 2` is not a constant.** In the parentheses of the question it has the value 2, but it is meant as
  a list.
- **A macro with the name of an enumerator** (`#define SAME SAME`) replaces it in `Constants`, as it does in C. If the
  macro is not a constant, neither is the name.

### Names of types

The first row that applies gives the name:

| In C | Name |
|---|---|
| A type with a typedef | The first typedef that names the type itself: `struct z_stream_s` is `z_stream` |
| Only a tag | The tag |
| No name, and a typedef of a pointer to it or of an array of it | `<typedef>_struct`, `<typedef>_union`, or `<typedef>_enum` |
| No name, type of a field | `<structure>_<field>`, also through arrays and pointers |
| An enumeration without any of these | No type: its members are constants |
| No name, in the parameters of a function | No type: a pointer to it is `void*` |
| A function, with a typedef of it or of a pointer to it | The typedef that is nearest to the function: after `typedef compare order;`, both are `compare` |
| A function without a typedef | `<function>_<parameter>`, `<structure>_<field>`, or `<function>_result`, or the name of the variable. A parameter without a name is `arg<number>` |

If the name is already taken, or is a type of the description itself (`struct u8`), `_struct`, `_union`, `_enum`, or
`_function` is added.

All typedefs of functions in the library's own files are described, also those that no function takes. libcurl, for
example, has callbacks that are only passed as variable arguments.

### What has no description

| In C | In the description |
|---|---|
| `long double`, `__int128`, `_BitInt`, `_Float16`, vectors, complex numbers, and `_Atomic` as a value | The function is in `skipped`, and the field in `omitted`. A pointer to such a type is `void*` |
| An enumeration of `__int128` (`enum e : __int128`) as a value | The same. The type itself is opaque |
| `va_list` | A parameter is `void*`, because the function receives a pointer. A field is in `omitted` |
| `int f()` without a prototype | `skipped`, except in C23, where it means `int f(void)` |
| Types of functions that would be in `skipped` if they were functions | `problem` instead of the result and the parameters. Pointers to them have a type all the same |
| Functions that take a transparent union, or take or return a structure without members, by value | `skipped` ([why](#structures-by-value)) |
| Bit-fields, `T data[]`, `T data[0]`, and fields whose type is an empty structure | `omitted` |
| Fields that are larger than 128 MiB or end after the first 128 MiB of a structure | `omitted`: the runtime loads no such type |
| Macros with parameters, and those whose value is not an integer, a string literal, or a floating-point literal | Nothing. `-v` says how many of the macros that were asked for are constants |

A variable of such a type is not in the description at all. Only `-v` names it, and its method returns `void*`.

## The types in the assembly

Structures, unions, enumerations, and types of functions are defined directly in the library's namespace under their C
names (`Zlib.z_stream`), so `using Zlib;` is enough to write them as in C.

[The usage guide](../usage.md#types-from-c-headers) lists which C# type each C type becomes. These have a reason that
the guide does not give:

- **`size_t` is `ulong`**, not `nuint`: the compiled code always reads 64 bits.
- **A plain `char` is `byte`**, because it is unsigned on AArch64.
- **A type without a definition is an empty structure**, so that C# distinguishes pointers to different types.
- **`T[N]` in structures and behind pointers is `InlineArray<N>_<element>`**, a structure with `[InlineArray(N)]`. A
  pointer to an array whose elements have no size, or that is larger than 128 MiB, is `void*`.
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
  but memory that C gets a pointer to has to come from `NativeMemory.AlignedAlloc`. The exported method aligns
  [structures by value](#structures-by-value) itself.
- **Constants are in a separate class**, so `using static Zlib.Constants;` makes `Z_OK` available without the
  functions.
- **The hash of the description** is in the attribute `AssemblyMetadata("Rilica.Types", "sha256:…")`. It covers the
  description as `TypeDescription.ToJson` writes it, without `source`, so it does not reveal paths or options of the
  build. The same hash means the same description. Different hashes do not prove different types: the hash also covers
  the order of the entries and texts such as `c` and `skipped`. Structures named in `CompilerOptions.Untyped` are
  covered without their fields, although the file still lists these.
- **A name that the compiler uses gets a `_` at the end** (`Exports_`). The compiler's own names are listed in
  `ModuleCompiler.IsNameOfCompiler`. `F0` and `Frame64` are known only by their form, because these types are created
  while functions are compiled. The same goes for an enumerator called `value__`, the name of the value in every .NET
  enumeration.

### Types of functions

A C function pointer is the address of an entry of the [function table](compiler-memory-and-calls.md#callbacks), which
contains a method and the type by which C may call it. Each type of function in the description is a structure that
contains such an address (`ModuleCompiler.CallbackTypes.cs`):

```csharp
public readonly struct alloc_func
{
    public alloc_func(delegate*<void*, uint, uint, void*> method);
    public alloc_func(void* pointer);
    public static implicit operator alloc_func(delegate*<void*, uint, uint, void*> method);
    public static implicit operator void*(alloc_func callback);
    public static implicit operator VariableArgument(alloc_func callback);
    // and the operators == and !=
}
```

- **It is not a function pointer of C#** (`delegate* unmanaged<…>`), because C# could call that, and the address is not
  code.
- **A constructor takes the method** (`new(&Method)`), because C# converts `&Method` only to function pointers, and not
  from there to a structure. The implicit conversion exists for `null`.
- **Each use of a method shares one entry** (`FunctionTable.ShareCallback`). The expression `new(&Method)` does not look
  like a registration. If each call took an entry of its own, a program that uses it in a loop would fill the table. An
  entry is found without a lock (2 to 7 ns), and `Callbacks.Free` throws an exception for it, because others may use it
  too.
- **.NET does not promise one address for a method.** Native AOT has two for a method of a generic class that shares its
  code. Such a method gets two entries, which both work but are not equal (`==`).
- **The constructor for `void*` checks the pointer** (`FunctionTable.CheckPointer`). C# converts every pointer to
  `void*` without a cast, also one to .NET or native code, which the program cannot call. Only addresses of entries that
  contain a function are valid, and numbers from −4095 to 4095, to which C can give a meaning. A wrong type is found
  only when C calls the function: C itself may keep a function pointer as another type. Pointers that C returns are not
  checked, nor is the pointer of a callback that was freed if another callback has its entry now.
- **The type in the entry is the one that clang gives a call in C** (`SignatureInProgram`). It comes from the
  description, so the constructor exists even if the program never calls such a function: otherwise, a macro of the
  build would decide whether C# code compiles. `-v` names these types, because such a callback may never be called.
- **Methods take `byte`, `short`, or `bool`,** although the compiled code passes 32 bits with undefined upper bits. The
  .NET runtime expects this from callers on x64 and Arm64 ([small
  arguments](https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/clr-abi.md#small-primitive-arguments)).
  On RISC-V, it expects extended values, so such a method could get a wrong value there (not tested). `bool` is the
  exception: any bit of the byte makes it `true`, but the value in C has only one. The compiled code therefore converts
  it to 0 or 1 in calls through pointers.

These types have only the constructor from `void*`, and no conversion from `null`:

| Type of function | Reason |
|---|---|
| With a `problem` in the description | Its parameters are unknown |
| With variable arguments | A C# method would receive only [the address of the area](#variable-arguments) |
| With a structure by value | The compiled code passes [a form of it](#structures-by-value) that differs from that of .NET |
| With an integer of less than 32 bits after eight integers or pointers | Such a parameter is in memory. There, .NET on macOS has 1 or 2 bytes for it, but the compiled code passes 4 |
| All, with `--callback-slots 0` | There are no entries for methods |

## The exports

A described export has only the typed method. With an additional untyped overload, C# would reject calls such as
`compress2(to, &length, from, 3, 5)` as ambiguous: the pointers fit the typed method better, and the constant `3` fits
`long` better than `ulong`. Exports that the description does not contain, or that `CompilerOptions.Untyped` names,
or that take or return [a structure in another form](#structures-by-value), keep the types of the IR. Functions that
are described but not exported are ignored.

- **Parameters have the names of the header.** [Variable arguments](#variable-arguments) are the last parameter,
  `arguments`.
- **`bool` arguments are normalized:** any non-zero byte is `true` in .NET, but only 1 is in C.
- **Results are converted to their size.** The IR leaves the upper bits of a `char` or `short` result undefined.
- **An exported variable** is a method that returns a pointer to its type: `int* verbose()`. For an array, it points
  to the first element, as the name of the array does in C: `byte** names()` for `const char *names[10]`.

### Variable arguments

The compiled function takes the address of an area that contains its variable arguments
([usage](../usage.md#types-of-exported-functions)). The exported method takes the values and makes the area
(`ModuleCompiler.VariableArguments.cs`):

```csharp
public static CURLcode curl_easy_setopt(void* curl, CURLoption option, params ReadOnlySpan<VariableArgument> arguments)
```

- **`VariableArgument` is a structure of 8 bytes** in the library's namespace. It exists only if a described export has
  variable arguments, but its name is always one of the compiler's own.
- **Its implicit conversions decide what C# can pass:** `void*`, `bool`, every integer type, `double`, and each
  enumeration and [type of function](#types-of-functions) of the description. Every integer type has its own conversion.
  Otherwise, a `byte` would be ambiguous, because C# can convert it to both `int` and `uint`. Integers are widened to 8
  bytes, so C can read a `long` where C# passes an `int`.
- **No overload takes the address of an area.** With a `void*` overload, C# would choose it for every argument that is a
  pointer, and C would read its arguments from the wrong memory. With a pointer to a type of its own, `null` would be
  ambiguous. Neither is needed: the area consists of 8-byte slots, so the span can describe every area, also one with
  values of 16 bytes.
- **The area has at least 64 bytes and is zeroed.** A function may read all registers that could contain arguments
  (`FunctionLowering.LeastList`). C# also converts a single `null` to an empty span, because `null` is a valid array;
  the zeroed area makes it a null pointer.
- **The area starts at a multiple of 16,** because C aligns values of 16 bytes to it.

Exports without a description keep their `void*`: they have no types that C# could check.

### Structures by value

The IR contains no structure where C passes one by value. clang has already replaced it by what the calling convention
of AArch64 uses ([Aggregates, and the calling convention of
AArch64](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64)), and the exported method
converts between the two. The first row that applies gives the form:

| Structure | Parameter in the IR | Result in the IR |
|---|---|---|
| One to four `float` or `double` of the same type, also above 16 bytes | `[N x float]`, `[N x double]` | A structure of its members |
| Only pointers, up to 16 bytes | `ptr`, `[2 x ptr]` from clang 21 on, before that as below | As below |
| Up to 8 bytes | `i64` | An integer of its size (`i24` for 3 bytes) |
| 9 to 16 bytes | `[2 x i64]` | `[2 x i64]` |
| Larger | `ptr`, the address of a copy | `void`, and an additional first parameter with the attribute `sret` |

- **The IR and the size decide** (`FormOfArgument`, `FormOfResult`), not the members. The compiler therefore does not
  repeat clang's classification, whose rules for unions, arrays, and `packed` are extensive. A form that belongs to
  another size is a [difference from the program](#the-comparison-with-the-program). There is one exception: `ptr` for
  a structure of up to 16 bytes is also a difference if one of its fields is not a pointer. It is then the address of a
  copy, because the program's structure is larger.
- **A form that is not in the table leaves the function untyped,** and `-v` says why:
  - `i128`: a structure of 16 bytes that is aligned to 16 bytes, for example because of an `__int128`.
  - Arrays of other types: a structure of only one to four `long double`, `_Float16`, or vectors of the same type. If it
    has more of them or other members too, it is passed as in the table, and only the field is missing.
- **Two kinds are not in the description at all,** because the IR does not show what they are: a function that takes a
  transparent union, which is passed like its first member, and one that takes or returns a structure without members,
  for which the IR has nothing. A structure that contains only bit-fields without a name counts as one without members.
- **An argument is read in parts of 8, 4, 2, and 1 bytes**, because reading 16 bytes of a structure of 12 bytes would
  read past its end.
- **A large argument is not copied again:** the parameter of the exported method already is the copy that C requires.
  The exceptions are structures that C aligns to more than 8 bytes. The compiled code can use instructions that require
  this alignment, but the JIT aligns parameters and locals only to 8 bytes. Such arguments and results are therefore in
  a larger local, at the first address in it with this alignment.
- **Bit-fields are preserved** when C# passes on a structure that it received, although it cannot name them: the .NET
  type has the size of C, and its whole content is copied.

## The comparison with the program

The description may not match the program, for example because the header was read with other macros. The compiler
therefore compares each described export with the function or variable in the IR, and each structure with
[the debug information](#structures-in-the-debug-information), and stops at a difference:

```text
the header and the compiled code disagree about 'compress2':
  parameter 4 'sourceLen' is 'uLong' (u64) in zlib.types.json, and i32 in the program
```

| Compared | Not compared |
|---|---|
| Number of parameters, and whether there are variable arguments | What a pointer points to |
| Width of integers and floating-point numbers | Sign of integers |
| Pointer, integer, or floating point | Values of enumerators and constants |
| Structures by value: whether one of this size has [this form](#structures-by-value), and the exact size of results above 16 bytes | Their fields, and the exact size of others |
| Size of variables | Everything else about variables |
| With `-g`: size of structures and unions, offsets and sizes of their fields | Types of fields |

The compiler does not know how the user can correct this. `CompileException.TypesError` tells the command line, which
names its option (`LibraryTypes.AdviceFor`).

An alias is compared with the function that it names. If none of the exported functions is in the description, that is
an error too: the header belongs to another library, or its declarations depend on a macro.

A name in `CompilerOptions.Untyped` is not compared. A function or variable then has the types of the program, and a
structure has no fields, like one that the header only declares. A function that takes or returns such a structure by
value has the types of the program too, and a field of such a type is omitted. The name of an enumeration or of a type
of function is an error, because these are not compared.

### Structures in the debug information

A header that is read without a `-D` of the build can give a structure too few fields. C then writes behind the
structure of C#. Most functions only have a pointer to it, so the IR shows the difference only in its debug information,
if the program was compiled with `-g`. Only a structure that is passed by value also has
[its form](#structures-by-value) in the IR.

- **`RecordReader` (`Rilica.Llvm`) reads the layouts** into `Module.Records` when the program has a description. It
  follows the metadata from the compile units (types of variables and casts) and the functions (types of parameters and,
  if the program was optimized, of local variables). LLVM's C API has no functions for the members of a structure or the
  target of a typedef, only for the operands of a node. The position of an operand changes between versions of LLVM, so
  the reader identifies operands by their kind.
- **With `--lto`, it reads them before the passes**, which remove functions and with them the way to their types.
- **`RecordComparison` looks for the type by its tag and by its typedef.** Each C file can have its own structure of
  the same name, so one that agrees is enough. A structure that no file uses is not in the debug information and not
  compared, and neither are those of machine code, whose debug information is not read. A type without a tag and a
  typedef (`<structure>_<field>`) is not compared itself, only its offset and size in the outer structure. If a type has
  several typedefs and no tag, only the first one is looked for.
- **C++ can have a type in another way than the header has it for C.** Types in functions, classes, and namespaces are
  ignored, and so are structures with a base.
- **A type agrees if its size is the same and it has the same fields with the same offsets and sizes**, without the
  bit-fields and the fields in `omitted`. Members of an unnamed structure or union count as fields of the outer type, as
  in the description.
- **The error names the file and line of the program's type.** This shows whether it is the type of the header at all:
  if only a file with a private structure of the same name was compiled with `-g`, the two are compared.
