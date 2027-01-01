using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>What the programs of <see cref="DebugInformationTests"/> import: a host that looks at who called it.</summary>
public static class DebugHost
{
    [ThreadStatic]
    private static List<StackTrace>? t_traces;

    /// <summary>Runs a program and returns the stack as it was at each of its calls of <see cref="host_trace"/>.</summary>
    public static StackTrace[] Record(Action run)
    {
        var traces = t_traces = [];
        try
        {
            run();
        }
        finally
        {
            t_traces = null;
        }

        return [.. traces];
    }

    public static void host_log(long value)
    {
    }

    /// <summary>What a host does for a kernel that dumps its stack: the stack trace of the runtime, with the files and lines it knows.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void host_trace() => t_traces?.Add(new StackTrace(fNeedFileInfo: true));
}

/// <summary>
/// The lines of the source that the compiler writes beside the code (a Portable PDB), by which a stack trace names
/// the C file and the line of a frame.
/// </summary>
public class DebugInformationTests
{
    // The tests count the lines: the first line of the text is line 1.
    //
    // The runtime runs the code of a test fully optimized, and what its JIT does to a small method takes the method's
    // frame from the stack: it puts the method into its caller, and a call that a return follows becomes a jump. So
    // every function here is long (PAD) and does something with what it called for
    private const string Source =
        """
        extern void host_log(long);
        extern void host_trace(void);
        #define P4 host_log(0); host_log(0); host_log(0); host_log(0);
        #define PAD P4 P4 P4 P4 P4 P4 P4 P4 P4 P4
        static inline void traced(long x) {
            host_log(x);
            host_trace();
        }
        static inline long checked(long x) {
            if (x > 3)
                __builtin_trap();
            return x;
        }
        __attribute__((noinline)) long leaf(long x) {
            PAD
            host_trace();
            return x + 1;
        }
        __attribute__((noinline)) long inlining(long x) {
            PAD
            traced(x);
            host_log(
                checked(x));
            return x + 2;
        }
        __attribute__((noinline)) long middle(long x) {
            PAD
            long y = leaf(x);
            host_log(y);
            return y + inlining(x);
        }
        long run(long x) {
            PAD
            long y =
                middle(x);
            return y + 1;
        }
        """;

    private static readonly Guid s_languageC = new("63A08714-FC37-11D2-904C-00C04FA302A1");

    private static CompiledProgram Build(DebugInformation debug, InlinedLines inlined = InlinedLines.Caller, string[]? clangOptions = null) =>
        CompiledProgram.Build(Source, new CompiledProgram.Options { ClangOptions = clangOptions ?? ["-g"], Compile = options => Configure(options, debug, inlined) });

    private static void Configure(CompilerOptions options, DebugInformation debug, InlinedLines inlined = InlinedLines.Caller)
    {
        options.DebugInformation = debug;
        options.InlinedLines = inlined;
        options.ImportBindings["env"] = new ImportBinding(typeof(DebugHost).Assembly.GetName().Name!, typeof(DebugHost).FullName!);
    }

    /// <summary>The frames of the program's own functions on a stack trace, and of the parts of them, innermost first.</summary>
    private static (string Function, string? File, int Line)[] FramesOf(StackTrace trace) =>
    [
        .. trace.GetFrames()
            .Where(frame => frame.GetMethod() is { DeclaringType.Name: "F0" } or { DeclaringType.Name: "Module", Name: not "Initialize" })
            .Select(frame => (frame.GetMethod()!.Name, Path.GetFileName(frame.GetFileName()), frame.GetFileLineNumber())),
    ];

    /// <summary>Calls <c>run</c> and returns what it threw (as it was thrown: not thrown again, which keeps the frames but not their lines).</summary>
    private static Exception Throws(CompiledProgram program, long argument)
    {
        var run = program.Type("Exports").GetMethod("run")!;
        return Assert.Throws<TargetInvocationException>(() => run.Invoke(null, [argument])).InnerException!;
    }

    [Theory]
    [InlineData(DebugInformation.Portable)]
    [InlineData(DebugInformation.Embedded)]
    public void AStackTraceTakenByTheHostNamesTheLineOfEachCall(DebugInformation debug)
    {
        using var program = Build(debug);
        var traces = DebugHost.Record(() => Assert.Equal(6L, program.Call<long>("run", 1L)));

        Assert.Equal(2, traces.Length);
        Assert.Equal([("leaf", "input.c", 16), ("middle", "input.c", 28), ("run", "input.c", 35)], FramesOf(traces[0]));
        Assert.Equal([("inlining", "input.c", 21), ("middle", "input.c", 30), ("run", "input.c", 35)], FramesOf(traces[1]));
    }

    [Fact]
    public void AFrameIsAtTheLineOfItsCallAndNotOfTheStatementThatUsesTheResult()
    {
        using var program = Build(DebugInformation.Embedded);
        var traces = DebugHost.Record(() => program.Call<long>("run", 1L));

        // `long y = middle(x); return y + 1;` is one expression of the code, which ends at the return on line 36
        Assert.Contains(("run", "input.c", 35), FramesOf(traces[0]));
    }

    [Theory]
    [InlineData(DebugInformation.Portable)]
    [InlineData(DebugInformation.Embedded)]
    public void TheStackTraceOfATrapNamesTheLineItIsAt(DebugInformation debug)
    {
        using var program = Build(debug);
        var exception = Throws(program, 5L);

        // The trap is code of `checked`, which the C compiler put into `inlining`: the line is that of the call there
        Assert.Equal(
            [("inlining", "input.c", 23), ("middle", "input.c", 30), ("run", "input.c", 35)],
            FramesOf(new StackTrace(exception, fNeedFileInfo: true)));
        Assert.Contains("input.c:line 23", exception.StackTrace);
    }

    /// <summary>
    /// A function that is several methods has two frames where one of the parts calls something. The part's names the line, and the function's
    /// says the function and no more: it is not at the line that its code happens to end with.
    /// </summary>
    [Fact]
    public void TheFrameOfAPartNamesTheLineItIsAt()
    {
        string cases = string.Concat(Enumerable.Range(0, 24).Select(static k => $"case {k}: APART host_log({k + 50}); PAD PAD PAD PAD\n APART host_trace();\n x += {k * k}; break;\n"));
        using var program = CompiledProgram.Build(
            $$"""
            extern void host_log(long);
            extern void host_trace(void);
            #define PAD host_log(1); host_log(2); host_log(3); host_log(4); host_log(5); host_log(6); host_log(7); host_log(8);
            #define APART __attribute__((nomerge))
            __attribute__((noinline)) long several(long x) {
                switch (x) {
            {{cases}}
                }
                host_log(x);
                return x + 1;
            }
            long run(long x) {
                PAD PAD PAD PAD PAD
                long y = several(x);
                host_log(y);
                return y;
            }
            """,
            new CompiledProgram.Options
            {
                ClangOptions = ["-g"],
                Compile = static options =>
                {
                    Configure(options, DebugInformation.Embedded);
                    (options.MethodLimits.Instructions, options.MethodLimits.SmallestPart, options.MethodLimits.InlinedParts) = (1000, 12, 0);
                },
            });

        int inParts = 0;
        for (int way = 0; way < 24; way++)
        {
            var frames = FramesOf(Assert.Single(DebugHost.Record(() => Assert.Equal((way * way) + way + 1L, program.Call<long>("run", (long)way)))));
            int line = 8 + (3 * way);
            Assert.Equal((line, "input.c"), (frames[0].Line, frames[0].File));
            Assert.Equal("run", frames[^1].Function);
            if (frames[0].Function != "several")
            {
                Assert.StartsWith("several$", frames[0].Function, StringComparison.Ordinal);
                Assert.Equal(("several", "input.c", 5), frames[1]);
                inParts++;
            }
        }

        Assert.NotEqual(0, inParts);
    }

    [Fact]
    public void CodeOfAnInlinedFunctionCanBeSaidToBeFromTheLineItWasWrittenAt()
    {
        using var program = Build(DebugInformation.Embedded, InlinedLines.Callee);

        // The frame still names `inlining`, the function the code is in, with a line of `traced` and of `checked`
        var traces = DebugHost.Record(() => program.Call<long>("run", 1L));
        Assert.Equal([("inlining", "input.c", 7), ("middle", "input.c", 30), ("run", "input.c", 35)], FramesOf(traces[1]));
        Assert.Equal(("inlining", "input.c", 11), FramesOf(new StackTrace(Throws(program, 5L), fNeedFileInfo: true))[0]);
    }

    [Fact]
    public void CodeOfNoLineIsOfTheLineBeforeItButOfTheFunctionsWhereABlockBegins()
    {
        // What a C compiler writes when it makes one of the same code on two lines: the code has no line, or line 0.
        // (The calls that fill the function are there for the reason PAD is)
        string padding = string.Concat(Enumerable.Repeat("  call void @host_log(i64 0), !dbg !7\n", 40));
        string source =
            $$"""
            target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
            target triple = "wasm64-unknown-unknown"

            declare void @host_log(i64)
            declare void @host_trace()

            define i64 @run(i64 %x) !dbg !4 {
            entry:
            {{padding}}  %first = icmp eq i64 %x, 1, !dbg !7
              br i1 %first, label %a, label %b, !dbg !7
            a:
              call void @host_log(i64 2), !dbg !8
              br label %join, !dbg !8
            b:
              call void @host_log(i64 3), !dbg !9
              br label %join, !dbg !9
            join:
              call void @host_trace()
              call void @host_log(i64 4), !dbg !10
              call void @host_trace(), !dbg !11
              call void @host_log(i64 5), !dbg !12
              ret i64 %x, !dbg !12
            }

            !llvm.dbg.cu = !{!0}
            !llvm.module.flags = !{!2}
            !0 = distinct !DICompileUnit(language: DW_LANG_C11, file: !1, producer: "test", isOptimized: true, runtimeVersion: 0, emissionKind: FullDebug)
            !1 = !DIFile(filename: "merged.c", directory: "/src")
            !2 = !{i32 2, !"Debug Info Version", i32 3}
            !4 = distinct !DISubprogram(name: "run", scope: !1, file: !1, line: 5, type: !5, scopeLine: 5, spFlags: DISPFlagDefinition | DISPFlagOptimized, unit: !0)
            !5 = !DISubroutineType(types: !6)
            !6 = !{}
            !7 = !DILocation(line: 10, column: 3, scope: !4)
            !8 = !DILocation(line: 20, column: 3, scope: !4)
            !9 = !DILocation(line: 30, column: 3, scope: !4)
            !10 = !DILocation(line: 40, column: 3, scope: !4)
            !11 = !DILocation(line: 0, scope: !4)
            !12 = !DILocation(line: 50, column: 3, scope: !4)
            """;
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(source), "merged.ll")],
            new CompiledProgram.Options { Compile = options => Configure(options, DebugInformation.Embedded) });
        var traces = DebugHost.Record(() => program.Call<long>("run", 1L));

        // The first call is where the two ways through the function meet. The code before it in the method is that
        // of line 30, which did not run: saying 30 would be a wrong line that looks right, and the line the function
        // is defined at says no more than is known
        Assert.Equal([("run", "merged.c", 5)], FramesOf(traces[0]));
        Assert.Equal([("run", "merged.c", 40)], FramesOf(traces[1]));
    }

    // ---- What is written ----

    private static SequencePoint[] PointsOf(MetadataReader metadata, MetadataReader pdb, string method)
    {
        var handle = metadata.MethodDefinitions.Single(handle =>
        {
            var definition = metadata.GetMethodDefinition(handle);
            return metadata.GetString(definition.Name) == method && metadata.GetString(metadata.GetTypeDefinition(definition.GetDeclaringType()).Name) == "F0";
        });
        return [.. pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle()).GetSequencePoints()];
    }

    /// <summary>At the end of this function is a place that is never reached, which has a line but no code: no line begins behind the method's code.</summary>
    [Fact]
    public void ALineWithoutCodeAtTheEndOfAMethodIsLeftOut()
    {
        const string Source = """
            target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
            target triple = "wasm64-unknown-unknown"

            define i64 @run(i64 %x) !dbg !4 {
              switch i64 %x, label %never [ i64 0, label %a
                                            i64 5, label %b ], !dbg !7
            a:
              ret i64 10, !dbg !8
            b:
              ret i64 20, !dbg !9
            never:
              unreachable, !dbg !10
            }

            !llvm.dbg.cu = !{!0}
            !llvm.module.flags = !{!2}
            !0 = distinct !DICompileUnit(language: DW_LANG_C11, file: !1, producer: "test", isOptimized: true, runtimeVersion: 0, emissionKind: FullDebug)
            !1 = !DIFile(filename: "never.c", directory: "/src")
            !2 = !{i32 2, !"Debug Info Version", i32 3}
            !4 = distinct !DISubprogram(name: "run", scope: !1, file: !1, line: 5, type: !5, scopeLine: 5, spFlags: DISPFlagDefinition | DISPFlagOptimized, unit: !0)
            !5 = !DISubroutineType(types: !6)
            !6 = !{}
            !7 = !DILocation(line: 10, column: 3, scope: !4)
            !8 = !DILocation(line: 20, column: 3, scope: !4)
            !9 = !DILocation(line: 30, column: 3, scope: !4)
            !10 = !DILocation(line: 40, column: 3, scope: !4)
            """;
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(Source), "never.ll")],
            new CompiledProgram.Options { Compile = static options => Configure(options, DebugInformation.Portable) });
        using var image = new PEReader(ImmutableArray.Create(program.Image));
        using var provider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(program.Symbols!));
        var points = PointsOf(image.GetMetadataReader(), provider.GetMetadataReader(), "run");
        int size = program.Type("F0").GetMethod("run")!.GetMethodBody()!.GetILAsByteArray()!.Length;
        Assert.Equal([10, 20, 30], points.Select(static point => point.StartLine).Where(static line => line != 5));
        Assert.All(points, point => Assert.InRange(point.Offset, 0, size - 1));
    }

    [Fact]
    public void ThePdbSaysForEveryMethodWhichLinesOfWhichFileItsCodeIsFrom()
    {
        using var program = Build(DebugInformation.Portable);
        using var image = new PEReader(ImmutableArray.Create(program.Image));
        var metadata = image.GetMetadataReader();
        using var provider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(program.Symbols!));
        var pdb = provider.GetMetadataReader();

        // A row for a method, at the method's own row, whether it has lines or not
        Assert.Equal(metadata.MethodDefinitions.Count, pdb.MethodDebugInformation.Count);

        var document = pdb.GetDocument(Assert.Single(pdb.Documents));
        Assert.Equal("input.c", Path.GetFileName(pdb.GetString(document.Name)));
        Assert.True(Path.IsPathRooted(pdb.GetString(document.Name)));
        Assert.Equal(s_languageC, pdb.GetGuid(document.Language));

        // The method's code has a line from its start on; then each line once where the code comes to it
        var points = PointsOf(metadata, pdb, "leaf");
        Assert.Equal((0, 15), (points[0].Offset, points[0].StartLine));
        Assert.Contains(points, point => point.StartLine == 16);
        Assert.All(points, point => Assert.False(point.IsHidden));
        Assert.All(points.Zip(points.Skip(1)), pair =>
        {
            Assert.True(pair.First.Offset < pair.Second.Offset);
            Assert.NotEqual(pair.First.StartLine, pair.Second.StartLine);
        });

        // A function of the compiler's own has no line
        var initialize = metadata.MethodDefinitions.Single(handle =>
        {
            var definition = metadata.GetMethodDefinition(handle);
            return metadata.GetString(definition.Name) == "Initialize" && metadata.GetString(metadata.GetTypeDefinition(definition.GetDeclaringType()).Name) == "Module";
        });
        Assert.True(pdb.GetMethodDebugInformation(initialize.ToDebugInformationHandle()).SequencePointsBlob.IsNil);
    }

    [Fact]
    public void TheAssemblyNamesItsPdbByNameIdentityAndChecksum()
    {
        using var program = Build(DebugInformation.Portable);
        using var image = new PEReader(ImmutableArray.Create(program.Image));
        using var provider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(program.Symbols!));
        var header = provider.GetMetadataReader().DebugMetadataHeader!;

        var entries = image.ReadDebugDirectory();
        var codeViewEntry = entries.Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
        var codeView = image.ReadCodeViewDebugDirectoryData(codeViewEntry);
        Assert.Equal("Rilica.Test.Program.pdb", codeView.Path);
        Assert.Equal(new BlobContentId(header.Id), new BlobContentId(codeView.Guid, codeViewEntry.Stamp));
        Assert.True(codeViewEntry.IsPortableCodeView);

        // The checksum is of the PDB as it is before its identity is written into it
        var checksum = image.ReadPdbChecksumDebugDirectoryData(entries.Single(entry => entry.Type == DebugDirectoryEntryType.PdbChecksum));
        byte[] unnamed = [.. program.Symbols!];
        unnamed.AsSpan(header.IdStartOffset, header.Id.Length).Clear();
        Assert.Equal("SHA256", checksum.AlgorithmName);
        Assert.Equal(SHA256.HashData(unnamed), checksum.Checksum);

        Assert.Contains(entries, entry => entry.Type == DebugDirectoryEntryType.Reproducible);
        Assert.DoesNotContain(entries, entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);

        // What a debugger does with the file beside the assembly: it is the assembly's own by these
        string directory = Path.GetTempPath();
        Assert.True(image.TryOpenAssociatedPortablePdb(
            Path.Combine(directory, "Rilica.Test.Program.dll"),
            path => path == Path.Combine(directory, "Rilica.Test.Program.pdb") ? new MemoryStream(program.Symbols!) : null,
            out var found,
            out string? foundPath));
        using (found)
        {
            Assert.Equal(Path.Combine(directory, "Rilica.Test.Program.pdb"), foundPath);
        }
    }

    [Fact]
    public void AnEmbeddedPdbSaysWhatOneOfItsOwnFileSays()
    {
        using var portable = Build(DebugInformation.Portable);
        using var embedded = Build(DebugInformation.Embedded);
        Assert.Null(embedded.Symbols);

        using var portableImage = new PEReader(ImmutableArray.Create(portable.Image));
        using var portableProvider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(portable.Symbols!));
        using var embeddedImage = new PEReader(ImmutableArray.Create(embedded.Image));
        var entries = embeddedImage.ReadDebugDirectory();
        Assert.DoesNotContain(entries, entry => entry.Type == DebugDirectoryEntryType.PdbChecksum);
        using var embeddedProvider = embeddedImage.ReadEmbeddedPortablePdbDebugDirectoryData(
            entries.Single(entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb));

        foreach (string method in (string[])["leaf", "inlining", "middle", "run"])
        {
            var expected = PointsOf(portableImage.GetMetadataReader(), portableProvider.GetMetadataReader(), method);
            var actual = PointsOf(embeddedImage.GetMetadataReader(), embeddedProvider.GetMetadataReader(), method);
            Assert.Equal(expected.Select(point => (point.Offset, point.StartLine, point.StartColumn)), actual.Select(point => (point.Offset, point.StartLine, point.StartColumn)));
        }
    }

    // ---- What is not changed ----

    /// <summary>The code of each method of an assembly, in the order of the methods.</summary>
    private static byte[][] CodeOf(byte[] file)
    {
        using var image = new PEReader(ImmutableArray.Create(file));
        var metadata = image.GetMetadataReader();
        return
        [
            .. metadata.MethodDefinitions.Select(handle =>
                metadata.GetMethodDefinition(handle).RelativeVirtualAddress is var address and not 0 ? image.GetMethodBody(address).GetILBytes()! : []),
        ];
    }

    [Fact]
    public void TheCodeIsTheSameWithTheLinesAndWithout()
    {
        using var plain = Build(DebugInformation.None, clangOptions: []);
        using var unused = Build(DebugInformation.None);
        using var portable = Build(DebugInformation.Portable);
        using var embedded = Build(DebugInformation.Embedded);
        using var callee = Build(DebugInformation.Embedded, InlinedLines.Callee);

        // What the C compiler wrote of the lines changes nothing when the lines are not asked for: the same file
        Assert.Equal(plain.Image, unused.Image);
        Assert.Null(unused.Symbols);
        using (var image = new PEReader(ImmutableArray.Create(unused.Image)))
        {
            Assert.DoesNotContain(image.ReadDebugDirectory(), entry => entry.Type is DebugDirectoryEntryType.CodeView or DebugDirectoryEntryType.EmbeddedPortablePdb);
        }

        // And when they are, the methods are the same code
        byte[][] code = CodeOf(plain.Image);
        Assert.Equal(code, CodeOf(portable.Image));
        Assert.Equal(code, CodeOf(embedded.Image));
        Assert.Equal(code, CodeOf(callee.Image));
    }

    private static LinkedProgram Link(byte[] bitcode)
    {
        var linker = new Linker.Linker(new LinkOptions { ExportAllFunctions = true });
        linker.Add(ModuleLoader.Load(bitcode, "input.c"));
        return linker.Link();
    }

    private static (byte[] Image, byte[] Symbols) Compile(byte[] bitcode, DebugInformation debug, ILogger? logger = null)
    {
        var options = new CompilerOptions { AssemblyName = "Rilica.Test.Program" };
        Configure(options, debug);
        using var image = new MemoryStream();
        using var symbols = new MemoryStream();
        Compiler.Compile(Link(bitcode), options, image, debug == DebugInformation.Portable ? symbols : null, logger);
        return (image.ToArray(), symbols.ToArray());
    }

    [Theory]
    [InlineData(DebugInformation.Portable)]
    [InlineData(DebugInformation.Embedded)]
    public void TheSameProgramGivesTheSameFiles(DebugInformation debug)
    {
        byte[] bitcode = Clang.CompileToBitcode(Source, "-g");
        var first = Compile(bitcode, debug);
        var second = Compile(bitcode, debug);

        Assert.Equal(first.Image, second.Image);
        Assert.Equal(first.Symbols, second.Symbols);
    }

    [Fact]
    public void AProgramThatWasCompiledWithoutLinesGetsAPdbOfNoneAndAWarning()
    {
        var warnings = new WarningLog();
        var (image, symbols) = Compile(Clang.CompileToBitcode(Source), DebugInformation.Portable, warnings);

        Assert.Contains("clang -g", Assert.Single(warnings.Messages));
        using var provider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(symbols));
        var pdb = provider.GetMetadataReader();
        Assert.Empty(pdb.Documents);
        Assert.All(pdb.MethodDebugInformation, handle => Assert.True(pdb.GetMethodDebugInformation(handle).SequencePointsBlob.IsNil));
        Assert.Equal(CodeOf(image).Length, pdb.MethodDebugInformation.Count);

        // A program with lines is not warned of
        warnings.Messages.Clear();
        Compile(Clang.CompileToBitcode(Source, "-g"), DebugInformation.Portable, warnings);
        Assert.Empty(warnings.Messages);
    }

    [Fact]
    public void APdbOfItsOwnFileNeedsSomewhereToBeWritten()
    {
        var options = new CompilerOptions { AssemblyName = "Rilica.Test.Program", DebugInformation = DebugInformation.Portable };
        Assert.Throws<ArgumentNullException>(() => Compiler.Compile(Link(Clang.CompileToBitcode(Source, "-g")), options, new MemoryStream()));
    }
}
