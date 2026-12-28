using System.Buffers.Binary;
using System.Text;
using Rilica.IR;
using Rilica.Llvm;

namespace Rilica.Linker.Tests;

/// <summary>What the linker makes of landing pads: the tables that personalities read, and the functions of the unwinder.</summary>
public class LandingTests
{
    private const string Declarations =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"

        @one = constant i64 1
        @two = constant i64 2
        @three = constant i64 3
        declare i32 @personality(...)
        declare void @callee()
        declare void @use(ptr, i32)
        declare i32 @llvm.eh.typeid.for.p0(ptr)

        """;

    private static Module Read(string source, string name = "input.ll") => ModuleLoader.Load(Encoding.UTF8.GetBytes(source), name);

    private static LinkedProgram Link(params string[] sources)
    {
        var linker = new Linker();
        for (int i = 0; i < sources.Length; i++)
        {
            linker.Add(Read(i == 0 ? Declarations + sources[i] : sources[i], $"input{i}.ll"));
        }

        return linker.Link();
    }

    private static Function FunctionOf(LinkedProgram program, string name) =>
        program.Modules.SelectMany(static module => module.Functions).Single(function => function.Name == name && !function.IsDeclaration);

    private static List<CallInst> CallsOf(Function function, string name) =>
        [.. function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>().Where(call => (call.Callee as Function)?.Name == name)];

    /// <summary>The bytes of a constant with the addresses in it, as the program's memory has them.</summary>
    private static byte[] Memory(LinkedProgram program, GlobalVariable variable)
    {
        long address = program.Chunks.SelectMany(static chunk => chunk.Members).Single(placed => placed.Variable == variable).Address;
        byte[] bytes = new byte[variable.ValueType.Size];
        foreach (var segment in program.DataSegments)
        {
            for (long at = Math.Max(address, segment.Address); at < Math.Min(address + bytes.Length, segment.Address + segment.Bytes.Length); at++)
            {
                bytes[at - address] = segment.Bytes[at - segment.Address];
            }
        }

        return bytes;
    }

    private static long Address(LinkedProgram program, string name) =>
        program.TryGetSymbolAddress(name, out long address) ? address : throw new InvalidOperationException($"no symbol {name}");

    private static byte[] Pointers(params long[] values)
    {
        byte[] bytes = new byte[8 * values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8 * i), values[i]);
        }

        return bytes;
    }

    [Fact]
    public void ATableSaysOfEachPadWhichTypesItTakes()
    {
        var program = Link(
            """
            define void @f() personality ptr @personality {
              invoke void @callee() to label %next unwind label %first
            next:
              invoke void @callee() to label %last unwind label %second
            last:
              invoke void @callee() to label %end unwind label %first
            end:
              ret void
            first:
              %p = landingpad { ptr, i32 } catch ptr @one catch ptr null
              ret void
            second:
              %q = landingpad { ptr, i32 } cleanup catch ptr @two
              ret void
            }
            """);

        var landed = CallsOf(FunctionOf(program, "f"), Unwinding.Landed);
        Assert.Equal(3, landed.Count);
        var slot = Assert.IsType<AllocaInst>(landed[0].Operands[0]);
        Assert.Same(slot, FunctionOf(program, "f").Blocks[0].Instructions[0]);
        Assert.All(landed, call =>
        {
            Assert.Same(slot, call.Operands[0]);
            Assert.Equal(Unwinding.Lander, ((Function)call.Operands[1]).Name);
            Assert.Equal("personality", ((Function)call.Operands[2]).Name);
            Assert.Same(landed[0].Operands[3], call.Operands[3]);
        });
        Assert.Equal([1, 2, 1], landed.Select(static call => ((ConstantInt)call.Operands[4]).SExtValue));

        // Two records of calls, the chains of what the pads take (types 1 and 2; type 3 and the cleanup), and the types back
        // from the end, which is 0x2A bytes behind the number that says so
        byte[] expected =
        [
            0xFF, 0x00, 0xAA, 0x80, 0x80, 0x00, 0x01, 0x08,
            0, 1, 1, 1,
            1, 1, 2, 5,
            1, 1, 2, 0,
            3, 1, 0, 0,
            .. Pointers(Address(program, "two"), 0, Address(program, "one")),
        ];
        Assert.Equal(expected, Memory(program, (GlobalVariable)landed[0].Operands[3]));
    }

    [Fact]
    public void ATableHasTheListsOfTypesThatPass()
    {
        var program = Link(
            """
            define void @f() personality ptr @personality {
              invoke void @callee() to label %next unwind label %first
            next:
              invoke void @callee() to label %end unwind label %second
            end:
              ret void
            first:
              %p = landingpad { ptr, i32 } filter [0 x ptr] zeroinitializer
              ret void
            second:
              %q = landingpad { ptr, i32 } catch ptr @three filter [2 x ptr] [ptr @one, ptr @two]
              ret void
            }
            """);

        // The first list is at 0 and is empty, and the second is at 1: they are -1 and -2
        var table = (GlobalVariable)CallsOf(FunctionOf(program, "f"), Unwinding.Landed)[0].Operands[3];
        byte[] expected =
        [
            0xFF, 0x00, 0xAA, 0x80, 0x80, 0x00, 0x01, 0x08,
            0, 1, 1, 1,
            1, 1, 2, 3,
            0x7F, 0,
            1, 1, 0x7E, 0,
            0, 0,
            .. Pointers(Address(program, "two"), Address(program, "one"), Address(program, "three")),
            0, 2, 3, 0,
            0, 0, 0, 0,
        ];
        Assert.Equal(expected, Memory(program, table));
    }

    [Fact]
    public void NumbersOfMoreThanSevenBitsAreWrittenInSeveralBytes()
    {
        // 200 pads, each for a type of its own: the numbers of types, of pads and of what they do pass 63 and 127
        const int Pads = 200;
        var source = new StringBuilder();
        for (int i = 0; i < Pads; i++)
        {
            source.AppendLine($"@type{i} = constant i64 {i}");
        }

        source.AppendLine("define void @f() personality ptr @personality {\n  br label %call0");
        for (int i = 0; i < Pads; i++)
        {
            source.AppendLine(
                $"""
                call{i}:
                  invoke void @callee() to label %call{i + 1} unwind label %pad{i}
                pad{i}:
                  %p{i} = landingpad {"{ ptr, i32 }"} catch ptr @type{i}
                  ret void
                """);
        }

        source.AppendLine($"call{Pads}:\n  ret void\n}}");
        var program = Link(source.ToString());
        byte[] table = Memory(program, (GlobalVariable)CallsOf(FunctionOf(program, "f"), Unwinding.Landed)[0].Operands[3]);

        // Read as a personality does it, for the pad that takes each type
        int at = 2, typesEnd = (int)Unsigned() + at;
        Assert.Equal(0, typesEnd % 8);
        Assert.Equal(1, table[at++]);
        int length = (int)Unsigned(), calls = at, actions = at + length;
        for (int i = 0; i < Pads; i++)
        {
            Assert.Equal((ulong)i, Unsigned());
            Assert.Equal(1UL, Unsigned());
            Assert.Equal((ulong)i + 1, Unsigned());
            int next = at + (table[at] < 0x80 ? 1 : 2);
            at = actions + (int)Unsigned() - 1;
            int type = Signed();
            Assert.Equal(0, table[at]);
            at = next;
            Assert.Equal(Address(program, $"type{i}"), BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(typesEnd - 8 * type)));
        }

        Assert.Equal(actions, at);

        ulong Unsigned()
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte part = table[at++];
                value |= (ulong)(part & 0x7F) << shift;
                if (part < 0x80)
                {
                    return value;
                }
            }
        }

        int Signed()
        {
            int from = at, value = (int)Unsigned(), bits = 7 * (at - from);
            return value << (32 - bits) >> (32 - bits);
        }
    }

    [Fact]
    public void APadHasWhatItIsEnteredWithFromTheFrame()
    {
        var program = Link(
            """
            define void @f() personality ptr @personality {
              invoke void @callee() to label %end unwind label %pad
            end:
              ret void
            pad:
              %p = landingpad { ptr, i32 } catch ptr @one
              %exception = extractvalue { ptr, i32 } %p, 0
              %selector = extractvalue { ptr, i32 } %p, 1
              %first = call i32 @llvm.eh.typeid.for.p0(ptr @one)
              %other = call i32 @llvm.eh.typeid.for.p0(ptr @two)
              call void @use(ptr %exception, i32 %first)
              call void @use(ptr %exception, i32 %other)
              resume { ptr, i32 } %p
            }
            """);

        var f = FunctionOf(program, "f");
        Assert.DoesNotContain(f.Blocks.SelectMany(static block => block.Instructions), static i => i.Op is Opcode.LandingPad or Opcode.Resume);
        var slot = CallsOf(f, Unwinding.Landed)[0].Operands[0];
        var pad = f.Blocks[2].Instructions;
        Assert.Same(slot, Assert.IsType<LoadInst>(pad[0]).Operands[0]);
        Assert.Same(slot, Assert.IsType<GetElementPtrInst>(pad[1]).Operands[0]);
        Assert.Same(pad[1], Assert.IsType<LoadInst>(pad[2]).Operands[0]);

        // A type that no pad of the function takes has a number of its own, which no pad is entered with
        Assert.Equal([1, 2], CallsOf(f, "use").Select(static call => ((ConstantInt)call.Operands[1]).SExtValue));

        var thrown = Assert.Single(CallsOf(f, Unwinding.Throw));
        var exception = Assert.IsType<ExtractValueInst>(Assert.Single(thrown.Operands));
        Assert.Equal([0], exception.Indices);
        Assert.Same(pad[4], exception.Operands[0]);
        Assert.Equal(Opcode.Unreachable, f.Blocks[2].Terminator.Op);
    }

    [Fact]
    public void AFunctionThatOnlyCleansUpNeedsNoPersonality()
    {
        // As C's cleanup attribute with -fexceptions has it: its personality is in libgcc
        var program = Link(
            """
            define void @f() personality ptr @personality {
              invoke void @callee() to label %end unwind label %pad
            end:
              ret void
            pad:
              %p = landingpad { ptr, i32 } cleanup
              resume { ptr, i32 } %p
            }
            """);
        Assert.Single(CallsOf(FunctionOf(program, "f"), Unwinding.Landed)[0].Operands);
        Assert.DoesNotContain(program.Imports, static import => import.Name == "personality");
        Assert.DoesNotContain(program.Modules, static module => module.Name == Unwinder.ModuleName);
    }

    [Theory]
    [InlineData("define ptr @g() { ret ptr @personality }")]
    [InlineData("define i32 @g() { %r = call i32 (...) @personality() ret i32 %r }")]
    [InlineData("@g = constant { i64, [1 x ptr] } { i64 1, [1 x ptr] [ptr getelementptr (i8, ptr @personality, i64 4)] }")]
    public void APersonalityThatIsNamedOtherwiseStays(string other)
    {
        var program = Link(
            $$"""
            {{other}}
            define void @f() personality ptr @personality {
              invoke void @callee() to label %end unwind label %pad
            end:
              ret void
            pad:
              %p = landingpad { ptr, i32 } cleanup
              ret void
            }
            """);
        Assert.Contains(program.Imports, static import => import.Name == "personality");
    }

    [Fact]
    public void MakesTheFunctionsOfTheUnwinderThatAreReferredTo()
    {
        var program = Link(
            """
            declare i32 @_Unwind_RaiseException(ptr)
            declare extern_weak i32 @_Unwind_Backtrace(ptr, ptr)
            define i32 @f(ptr %e) { %r = call i32 @_Unwind_RaiseException(ptr %e) ret i32 %r }
            define ptr @g() { ret ptr @_Unwind_Backtrace }
            """);
        var made = program.Modules.Single(static module => module.Name == Unwinder.ModuleName);
        Assert.Equal("_Unwind_RaiseException", Assert.Single(made.Functions).Name);
        Assert.DoesNotContain(program.Imports, static import => import.Name.StartsWith("_Unwind", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnwinderOfAnotherLibraryIsLeftToAProgramThatCatchesNothing()
    {
        const string Library =
            """
            target triple = "aarch64-unknown-linux-musl"
            define i32 @_Unwind_RaiseException(ptr %e) { ret i32 5 }
            """;
        const string Throws = "declare i32 @_Unwind_RaiseException(ptr)\ndefine i32 @g(ptr %e) { %r = call i32 @_Unwind_RaiseException(ptr %e) ret i32 %r }\n";
        Assert.DoesNotContain(Link(Throws, Library).Modules, static module => module.Name == Unwinder.ModuleName);

        var error = Assert.Throws<LinkException>(() => Link(
            Throws +
            """
            define void @f() personality ptr @personality {
              invoke void @callee() to label %end unwind label %pad
            end:
              ret void
            pad:
              %p = landingpad { ptr, i32 } cleanup
              ret void
            }
            """,
            Library));
        Assert.Contains("input1.ll defines '_Unwind_RaiseException'", error.Message);
        Assert.Contains("input0.ll", error.Message);
        Assert.Contains("libunwind", error.Message);
    }
}
