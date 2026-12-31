using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Interpreters whose loop holds more values than there are registers that calls keep (<c>FunctionCompiler.Interpreters.cs</c>):
/// what changes with each instruction is set aside around calls, and the rest is in memory. That is to change no result, so
/// random programs are run by them and by a model.
/// </summary>
public class InterpreterRegisterTests
{
    private const int Constants = 12;

    /// <summary>What <c>work</c> does: something else each time, so that no call may be left out or change its place.</summary>
    private sealed class Worker
    {
        private long _calls;

        public long Work(long value) => (value * 7) + ++_calls;
    }

    private delegate (long X, long Y) Step(long x, long y, long operand, long[] constants, Worker worker);

    /// <summary>
    /// The instructions: the blocks of each, where <c>#</c> stands for its number and <c>%o#</c> is its operand, the block it
    /// ends in, the values that <c>x</c> and <c>y</c> have after it, and what it does.
    /// </summary>
    private static List<(string Blocks, string End, string X, string Y, Step Step)> Instructions(bool callsItself)
    {
        List<(string, string, string, string, Step)> all =
        [
            ("%x# = add i64 %x, %o#", "op#", "%x#", "%y", static (x, y, o, k, w) => (x + o, y)),
            // One call, with everything needed after it, and one with a value that is not
            ("%w# = call i64 @work(i64 %o#)\n%x# = add i64 %x, %w#", "op#", "%x#", "%y", static (x, y, o, k, w) => (x + w.Work(o), y)),
            ("%w# = call i64 @work(i64 %x)", "op#", "%w#", "%y", static (x, y, o, k, w) => (w.Work(x), y)),
            // Calls in a row, with uses between and without
            ("%a# = call i64 @work(i64 %x)\n%b# = call i64 @work(i64 %y)\n%y# = add i64 %y, %b#", "op#", "%a#", "%y#", static (x, y, o, k, w) =>
            {
                long a = w.Work(x);
                return (a, y + w.Work(y));
            }),
            ("%a# = call i64 @work(i64 1)\n%b# = call i64 @work(i64 %a#)\n%c# = call i64 @work(i64 %b#)\n%x# = xor i64 %x, %c#", "op#", "%x#", "%y", static (x, y, o, k, w) => (x ^ w.Work(w.Work(w.Work(1))), y)),
            // A call among the operands of what uses the value
            ("%w# = call i64 @work(i64 %o#)\n%x# = sub i64 %x, %w#", "op#", "%x#", "%y", static (x, y, o, k, w) => (x - w.Work(o), y)),
            ("%w# = call i64 @work(i64 %o#)\n%x# = sub i64 %w#, %x", "op#", "%x#", "%y", static (x, y, o, k, w) => (w.Work(o) - x, y)),
            // What was read for this instruction, needed after a call
            ("%w# = call i64 @work(i64 %x)\n%s# = and i32 %this, -256\n%z# = zext i32 %s# to i64\n%x# = xor i64 %w#, %z#", "op#", "%x#", "%y", static (x, y, o, k, w) => (w.Work(x) ^ (o << 8), y)),
            // A call on one way of two, and one on each
            ("%d# = trunc i64 %x to i1\nbr i1 %d#, label %odd#, label %join#\nodd#:\n%w# = call i64 @work(i64 %y)\nbr label %join#\njoin#:\n%x# = phi i64 [ %x, %op# ], [ %w#, %odd# ]", "join#", "%x#", "%y",
                static (x, y, o, k, w) => ((x & 1) != 0 ? w.Work(y) : x, y)),
            ("%d# = trunc i64 %y to i1\nbr i1 %d#, label %odd#, label %even#\nodd#:\n%w# = call i64 @work(i64 %o#)\nbr label %join#\neven#:\n%v# = call i64 @work(i64 %x)\n%u# = add i64 %v#, %y\nbr label %join#\njoin#:\n%y# = phi i64 [ %w#, %odd# ], [ %u#, %even# ]\n%z# = call i64 @work(i64 %y#)\n%x# = add i64 %z#, %x",
                "join#", "%x#", "%y#", static (x, y, o, k, w) =>
                {
                    y = (y & 1) != 0 ? w.Work(o) : w.Work(x) + y;
                    return (w.Work(y) + x, y);
                }),
            // A value that is needed after a call and changes before the next: by the code, and where two ways meet
            ("%a# = call i64 @work(i64 %o#)\n%c# = xor i64 %a#, 5\n%s# = add i64 %x, %a#\n%x# = add i64 %s#, %c#\n%b# = call i64 @work(i64 %o#)\n%y# = add i64 %y, %b#", "op#", "%x#", "%y#",
                static (x, y, o, k, w) =>
                {
                    long a = w.Work(o);
                    return (x + a + (a ^ 5), y + w.Work(o));
                }),
            ("%a# = call i64 @work(i64 %o#)\n%d# = trunc i64 %a# to i1\nbr i1 %d#, label %odd#, label %join#\nodd#:\n%s# = add i64 %x, %y\nbr label %join#\njoin#:\n%x# = phi i64 [ 77, %op# ], [ 78, %odd# ]\n%u# = phi i64 [ %y, %op# ], [ %s#, %odd# ]\n%b# = call i64 @work(i64 %x#)\n%y# = add i64 %u#, %b#",
                "join#", "%x#", "%y#", static (x, y, o, k, w) =>
                {
                    (x, y) = (w.Work(o) & 1) != 0 ? (78, x + y) : (77, y);
                    return (x, y + w.Work(x));
                }),
            // A loop of calls
            ("%n# = and i64 %o#, 3\nbr label %loop#\nloop#:\n%i# = phi i64 [ 0, %op# ], [ %j#, %loop# ]\n%s# = phi i64 [ %x, %op# ], [ %t#, %loop# ]\n%w# = call i64 @work(i64 %i#)\n%t# = add i64 %s#, %w#\n%j# = add i64 %i#, 1\n%e# = icmp ugt i64 %j#, %n#\nbr i1 %e#, label %done#, label %loop#\ndone#:\n%y# = xor i64 %y, %t#",
                "done#", "%x", "%y#", static (x, y, o, k, w) =>
                {
                    long sum = x;
                    for (long i = 0; i <= (o & 3); i++)
                    {
                        sum += w.Work(i);
                    }

                    return (x, y ^ sum);
                }),
            // Each is the other afterwards
            ("%w# = call i64 @work(i64 %y)", "op#", "%y", "%x", static (x, y, o, k, w) =>
            {
                w.Work(y);
                return (y, x);
            }),
            ("%x# = mul i64 %x, 3", "op#", "%y", "%x#", static (x, y, o, k, w) => (y, x * 3)),
            // Comparisons of memory, which only read it: one that a condition may pass over, and two that are computed where they are
            // used, in any order. What is needed after them is needed after a call then
            ("%n# = load i64, ptr @length\n%f# = trunc i64 %x to i1\n%p# = and i64 %y, 3\n%q# = getelementptr i8, ptr @names, i64 %p#\n%m# = call i32 @rilica.memory.compare(ptr @names, ptr %q#, i64 %n#)\n%e# = icmp eq i32 %m#, 0\n%t# = and i1 %f#, %e#\nbr i1 %t#, label %both#, label %join#\nboth#:\n%b# = add i64 %y, 9\nbr label %join#\njoin#:\n%y# = phi i64 [ %y, %op# ], [ %b#, %both# ]\n%w# = call i64 @work(i64 %o#)\n%x# = add i64 %x, %w#",
                "join#", "%x#", "%y#", static (x, y, o, k, w) => (x + w.Work(o), (x & 1) != 0 && (y & 3) == 0 ? y + 9 : y)),
            ("%n# = load i64, ptr @length\n%s# = add i64 %x, %y\n%w# = call i64 @work(i64 %s#)\n%p# = and i64 %y, 3\n%q# = getelementptr i8, ptr @names, i64 %p#\n%m# = call i32 @rilica.memory.compare(ptr @names, ptr %q#, i64 %n#)\n%g# = and i64 %x, 3\n%h# = getelementptr i8, ptr @names, i64 %g#\n%l# = call i32 @rilica.memory.compare(ptr %h#, ptr @names, i64 %n#)\n%e# = icmp slt i32 %m#, 0\n%f# = icmp sgt i32 %l#, 0\n%a# = zext i1 %e# to i64\n%b# = zext i1 %f# to i64\n%c# = shl i64 %a#, 1\n%d# = sub i64 %b#, %c#\n%x# = add i64 %x, %d#\n%y# = xor i64 %y, %w#",
                "op#", "%x#", "%y#", static (x, y, o, k, w) => (x + ((x & 3) != 0 ? 1 : 0) - ((y & 3) != 0 ? 2 : 0), y ^ w.Work(x + y))),
            // Constants that are read several times: before a call and after it, on ways that meet again, one of which calls something, and in a loop
            ("%a# = xor i64 %x, %k2\n%b# = mul i64 %a#, %k2\n%w# = call i64 @work(i64 %b#)\n%c# = add i64 %w#, %k2\n%x# = xor i64 %c#, %k2\n%y# = add i64 %y, %k2", "op#", "%x#", "%y#",
                static (x, y, o, k, w) => ((w.Work((x ^ k[2]) * k[2]) + k[2]) ^ k[2], y + k[2])),
            ("%d# = trunc i64 %x to i1\n%a# = add i64 %y, %k3\nbr i1 %d#, label %odd#, label %even#\nodd#:\n%w# = call i64 @work(i64 %k3)\nbr label %join#\neven#:\n%v# = mul i64 %a#, %k3\nbr label %join#\njoin#:\n%m# = phi i64 [ %w#, %odd# ], [ %v#, %even# ]\n%n# = xor i64 %m#, %k3\n%y# = add i64 %n#, %a#",
                "join#", "%k3", "%y#", static (x, y, o, k, w) => (k[3], (((x & 1) != 0 ? w.Work(k[3]) : (y + k[3]) * k[3]) ^ k[3]) + y + k[3])),
            ("%n# = and i64 %o#, 7\nbr label %loop#\nloop#:\n%i# = phi i64 [ 0, %op# ], [ %j#, %next.# ]\n%s# = phi i64 [ %k1, %op# ], [ %u#, %next.# ]\n%a# = mul i64 %s#, %k1\n%b# = xor i64 %a#, %k0\n%l# = and i64 %b#, 3\n%e# = icmp eq i64 %l#, 0\nbr i1 %e#, label %maybe#, label %next.#\nmaybe#:\n%g# = and i64 %b#, 4\n%h# = icmp eq i64 %g#, 0\nbr i1 %h#, label %perhaps#, label %next.#\nperhaps#:\n%q# = and i64 %b#, 8\n%r# = icmp eq i64 %q#, 0\nbr i1 %r#, label %call#, label %next.#\ncall#:\n%w# = call i64 @work(i64 %k0)\nbr label %next.#\nnext.#:\n%t# = phi i64 [ %b#, %loop# ], [ %b#, %maybe# ], [ %b#, %perhaps# ], [ %w#, %call# ]\n%u# = add i64 %t#, %k1\n%j# = add i64 %i#, 1\n%f# = icmp ugt i64 %j#, %n#\nbr i1 %f#, label %done#, label %loop#\ndone#:\n%x# = add i64 %x, %u#",
                "done#", "%x#", "%y", static (x, y, o, k, w) =>
                {
                    long sum = k[1];
                    for (long i = 0; i <= (o & 7); i++)
                    {
                        sum = (sum * k[1]) ^ k[0];
                        sum = ((sum & 15) == 0 ? w.Work(k[0]) : sum) + k[1];
                    }

                    return (x + sum, y);
                }),
            // The function's own frame, before calls and after them, and one behind another
            ("%c# = getelementptr i64, ptr %cells, i64 1\nstore i64 %x, ptr %cells\nstore i64 %y, ptr %c#\n%w# = call i64 @work(i64 %o#)\n%x# = load i64, ptr %c#\n%y# = load i64, ptr %cells", "op#", "%x#", "%y#", static (x, y, o, k, w) =>
            {
                w.Work(o);
                return (y, x);
            }),
            // The interpreter itself, for a program that ends at once (the locals of a function that calls itself are shared)
            (callsItself ? "%w# = call i64 @run(ptr @nothing, i64 %o#, ptr %constants)\n%x# = add i64 %x, %w#" : "%x# = add i64 %o#, %x", "op#", "%x#", "%y", static (x, y, o, k, w) => (x + o, y)),
        ];
        for (int times = 38; times <= 40; times++)
        {
            // Long ones, which are methods of their own where the function has parts: one value changes, or none
            int calls = times;
            var blocks = new StringBuilder("%l#.0 = add i64 %x, 1\n");
            for (int i = 0; i < calls; i++)
            {
                blocks.Append($"%w#.{i} = call i64 @work(i64 %l#.{i})\n%l#.{i + 1} = xor i64 %w#.{i}, %y\n");
            }

            all.Add((blocks.ToString(), "op#", calls == 40 ? "%x" : $"%l#.{calls}", "%y", (x, y, o, k, w) =>
            {
                long l = x + 1;
                for (int i = 0; i < calls; i++)
                {
                    l = w.Work(l) ^ y;
                }

                return (calls == 40 ? x : l, y);
            }));
        }

        for (int i = 0; i < Constants; i++)
        {
            int constant = i;
            all.Add(($"%x# = xor i64 %x, %k{i}\n%y# = add i64 %y, %x#", "op#", "%x#", "%y#", (x, y, o, k, w) => (x ^ k[constant], y + (x ^ k[constant]))));
        }

        return all;
    }

    /// <summary>The interpreter, with so many constants of the loop, and so many values more that change with each instruction.</summary>
    private static string Interpreter(int constants, int more, bool callsItself = false)
    {
        var text = new StringBuilder("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            @calls = internal global i64 0
            @nothing = internal constant i32 255
            @names = internal global [16 x i8] c"abcdefghijklmnop"
            @length = global i64 4
            declare i32 @rilica.memory.compare(ptr, ptr, i64)
            define internal i64 @work(i64 %value) noinline {
              %before = load i64, ptr @calls
              %after = add i64 %before, 1
              store i64 %after, ptr @calls
              %much = mul i64 %value, 7
              %result = add i64 %much, %after
              ret i64 %result
            }
            define void @begin() {
              store i64 0, ptr @calls
              ret void
            }
            define i64 @run(ptr %code, i64 %seed, ptr %constants) {
            entry:
              %cells = alloca [2 x i64]

            """);
        for (int i = 0; i < constants; i++)
        {
            text.Append($"  %at{i} = getelementptr i64, ptr %constants, i64 {i}\n  %k{i} = load i64, ptr %at{i}\n");
        }

        var instructions = Instructions(callsItself);
        int count = instructions.Count - Constants + constants;
        string Ends(Func<int, string> of) => string.Join(", ", Enumerable.Range(0, count).Select(i => $"[ {of(i)}, %{instructions[i].End.Replace("#", $"{i}")} ]"));
        text.Append($"""
              br label %start
            start:
              %pc = phi ptr [ %code, %entry ], {Ends(static i => $"%next{i}")}
              %x = phi i64 [ %seed, %entry ], {Ends(i => instructions[i].X.Replace("#", $"{i}"))}
              %y = phi i64 [ 0, %entry ], {Ends(i => instructions[i].Y.Replace("#", $"{i}"))}

            """);
        for (int i = 0; i < more; i++)
        {
            text.Append($"  %m{i} = phi i64 [ {i}, %entry ], {Ends(at => $"%m{i}.{at}")}\n");
        }

        text.Append($"  %this = load i32, ptr %pc\n  %op = and i32 %this, 255\n  switch i32 %op, label %end [ {string.Join(' ', Enumerable.Range(0, count).Select(static i => $"i32 {i}, label %op{i}"))} ]\n");
        for (int i = 0; i < count; i++)
        {
            text.Append($"op#:\n%high# = lshr i32 %this, 8\n%o# = zext i32 %high# to i64\n{instructions[i].Blocks}\n%next# = getelementptr i8, ptr %pc, i64 4\n".Replace("#", $"{i}"));
            for (int m = 0; m < more; m++)
            {
                text.Append($"%m{m}.{i} = add i64 %m{m}, {i + m}\n");
            }

            text.Append("br label %start\n");
        }

        text.Append("end:\n%r = mul i64 %y, 31\n%sum0 = add i64 %r, %x\n");
        for (int m = 0; m < more; m++)
        {
            text.Append($"%sum{m + 1} = add i64 %sum{m}, %m{m}\n");
        }

        return text.Append($"ret i64 %sum{more}\n}}\n").ToString();
    }

    private static CompiledProgram Build(string text, AddressModel model, int instructions) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(text), "interpreter.ll")], new CompiledProgram.Options
        {
            Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model),
            Compile = options =>
            {
                options.MethodLimits.Instructions = instructions;
                options.MethodLimits.LocalReferences = instructions;
                options.MethodLimits.Blocks = instructions / 5;
                options.MethodLimits.CodeSize = instructions * 4;
                options.MethodLimits.SmallestPart = 100;
            },
        });

    private static MethodInfo[] PartsOf(CompiledProgram program) =>
        [.. program.Type("Module").GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(static method => method.Name.StartsWith("run$", StringComparison.Ordinal))];

    /// <summary>The locals that are places in memory for the JIT, with the function's frame apart, whose address the code needs.</summary>
    private static int[] PlacesOf(CompiledProgram program)
    {
        var locals = program.Type("F0").GetMethod("run")!.GetMethodBody()!.LocalVariables;
        return [.. MethodCode.LocalsOf(program, "run").Addressed.Distinct().Where(local => locals[local].LocalType is { IsPrimitive: true } or { IsPointer: true })];
    }

    [Theory]
    [InlineData(AddressModel.Host, false, 20_000)]
    [InlineData(AddressModel.Host, true, 20_000)]
    [InlineData(AddressModel.Host, false, 1250)]
    [InlineData(AddressModel.Host, true, 1250)]
    [InlineData(AddressModel.Isolated, false, 20_000)]
    [InlineData(AddressModel.Isolated, true, 20_000)]
    [InlineData(AddressModel.Isolated, false, 1300)]
    [InlineData(AddressModel.Isolated, true, 1300)]
    [InlineData(AddressModel.Host, false, 20_000, true)]
    [InlineData(AddressModel.Host, false, 1250, true)]
    [InlineData(AddressModel.Isolated, false, 20_000, true)]
    public unsafe void ItRunsAsTheModel(AddressModel model, bool callsItself, int limit, bool hasLoopBefore = false)
    {
        string source = Interpreter(Constants, more: 0, callsItself);
        if (hasLoopBefore)
        {
            // Two of the constants are what a loop has at its end, which has them in each round
            source = source.Replace("%entry ]", "%rest ]").Replace("  %k0 = load i64, ptr %at0\n", "").Replace("  %k1 = load i64, ptr %at1\n", """
                  %step = load i64, ptr %at0
                  br label %before
                before:
                  %p = phi i64 [ 9, %entry ], [ %k0, %before ]
                  %n = phi i64 [ 0, %entry ], [ %k1, %before ]
                  %k0 = add i64 %p, %step
                  %k1 = add i64 %n, 1
                  %again = icmp ult i64 %k1, 5
                  br i1 %again, label %before, label %rest
                rest:

                """);
        }

        var instructions = Instructions(callsItself);
        using var program = Build(source, model, limit);
        var parts = PartsOf(program);
        Assert.Equal(limit < 20_000, parts.Length > 0);

        // (the function's frame is not one of theirs)
        Assert.All(parts, static part => Assert.DoesNotContain(part.GetMethodBody()!.LocalVariables, static local => local.LocalType is { IsValueType: true, IsPrimitive: false }));
        var random = new Random(12);
        for (int round = 0; round < 40; round++)
        {
            int[] code = [.. Enumerable.Range(0, 100).Select(_ => random.Next(instructions.Count) | (random.Next(1 << 20) << 8)), 255];
            long seed = random.NextInt64(), x = seed, y = 0;
            long[] constants = [.. Enumerable.Range(0, Constants).Select(_ => random.NextInt64())];
            var worker = new Worker();
            long[] given = [.. constants];
            if (hasLoopBefore)
            {
                (constants[0], constants[1]) = (9 + (5 * constants[0]), 5);
            }

            foreach (int instruction in code.SkipLast(1))
            {
                (x, y) = instructions[instruction & 255].Step(x, y, instruction >> 8, constants, worker);
            }

            long result;
            program.Call("begin");
            if (model == AddressModel.Host)
            {
                fixed (int* at = code)
                fixed (long* constant = given)
                {
                    result = program.Call<long>("run", (nint)at, seed, (nint)constant);
                }
            }
            else
            {
                const long Code = 1 << 20, Constant = Code + 4096;
                MemoryMarshal.AsBytes(code.AsSpan()).CopyTo(program.Memory.GetSpan(Code, code.Length * sizeof(int)));
                MemoryMarshal.AsBytes(given.AsSpan()).CopyTo(program.Memory.GetSpan(Constant, given.Length * sizeof(long)));
                result = program.Call<long>("run", Code, seed, Constant);
            }

            Assert.Equal((y * 31) + x, result);
        }
    }

    /// <summary>At <c>-O0</c> each variable is in memory, and nothing is set aside or at rest.</summary>
    [Fact]
    public void RandomInterpretersRunTheSameAsWithoutIt()
    {
        int atRest = 0, parted = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            string source = new RandomInterpreter(seed).Source(), triple = seed % 3 == 0 ? Clang.Triple : Clang.TripleAArch64;
            using var plain = Build("-O0", limit: 100_000);
            using var program = Build(seed % 4 == 0 ? "-O2" : "-O1", limit: seed % 5 < 2 ? 1500 : 100_000);
            atRest += MethodCode.LocalsOf(program, "f").Addressed.Distinct().Count() >= Constants ? 1 : 0;
            parted += program.Type("Module").GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Any(static method => method.Name.StartsWith("f$", StringComparison.Ordinal)) ? 1 : 0;
            Assert.Equal((seed, string.Join(' ', Enumerable.Range(0, 20).Select(round => plain.Call("run", round)))), (seed, string.Join(' ', Enumerable.Range(0, 20).Select(round => program.Call("run", round)))));

            CompiledProgram Build(string level, int limit) => CompiledProgram.Build(source, new CompiledProgram.Options
            {
                ClangOptions = [level, "-fwrapv"],
                Triple = triple,
                Link = options => options.AddressModel = seed % 2 == 0 ? AddressModel.Host : AddressModel.Isolated,
                Compile = options => LimitMethods(options, limit),
            });
        }

        Assert.True(atRest >= 20 && parted >= 10, $"{atRest} have something at rest, {parted} have parts");
    }

    /// <summary>
    /// The same where calls throw what an instruction catches: what is read after such a call is not in a register where the exception came out of it.
    /// </summary>
    [Fact]
    public void RandomInterpretersThatCatchRunTheSameAsWithoutIt()
    {
        int atRest = 0;
        for (int seed = 0; seed < 30; seed++)
        {
            string source = new RandomInterpreter(seed, throws: true).Source();
            using var plain = Build("-O0", limit: 100_000);
            using var program = Build(seed % 4 == 0 ? "-O2" : "-O1", limit: seed % 5 < 2 ? 1500 : 100_000);
            atRest += MethodCode.LocalsOf(program, "f").Addressed.Distinct().Count() >= Constants ? 1 : 0;
            Assert.Equal((seed, string.Join(' ', Enumerable.Range(0, 20).Select(round => plain.Call("run", round)))), (seed, string.Join(' ', Enumerable.Range(0, 20).Select(round => program.Call("run", round)))));
            Assert.Equal(0, program.Call<int>("exceptions_alive"));

            CompiledProgram Build(string level, int limit) => CompiledProgram.Build(ExceptionRuntime.Modules(source, level, options: "-fwrapv"), new CompiledProgram.Options
            {
                Link = options => options.AddressModel = seed % 2 == 0 ? AddressModel.Host : AddressModel.Isolated,
                Compile = options => LimitMethods(options, limit),
            });
        }

        Assert.True(atRest >= 25, $"{atRest} have something at rest");
    }

    private static void LimitMethods(CompilerOptions options, int limit)
    {
        options.MethodLimits.Instructions = limit;
        options.MethodLimits.LocalReferences = limit;
        options.MethodLimits.Blocks = limit / 5;
        options.MethodLimits.CodeSize = limit * 4;
        options.MethodLimits.SmallestPart = 40;
    }

    /// <summary>
    /// The JIT is told that a local is a place in memory by its address. Those are the constants, and one more for each value that
    /// changes, with the instruction itself. Where all have registers, and where so many change that setting them aside is more than it saves, there are none.
    /// Two more are of the loop within an instruction that seldom calls something (<c>FunctionCompiler.SeldomCalls.cs</c>).
    /// </summary>
    [Theory]
    [InlineData(Constants, 0, Constants + 4 + 2)]
    [InlineData(Constants, 1, Constants + 5 + 2)]
    [InlineData(Constants, 2, 2)]
    [InlineData(4, 0, 0)]
    public void ValuesAreInMemoryOnlyWhereRegistersAreShort(int constants, int more, int places)
    {
        using var program = Build(Interpreter(constants, more), AddressModel.Host, instructions: 20_000);
        Assert.Equal(places, PlacesOf(program).Length);
    }

    /// <summary>
    /// What is at rest is loaded once for several reads, and again after a call: a constant (the first instruction is another one here), and
    /// the frame's address, which only a function with parts has there.
    /// </summary>
    [Theory]
    [InlineData("%x0 = add i64 %x, %k2", 1)]
    [InlineData("%a0 = xor i64 %x, %k2\n%b0 = mul i64 %a0, %k2\n%x0 = add i64 %b0, %k2", 1)]
    [InlineData("%a0 = xor i64 %x, %k2\n%b0 = mul i64 %a0, %k3\n%c0 = xor i64 %b0, %k2\n%x0 = add i64 %c0, %k3", 2)]
    [InlineData("%w0 = call i64 @work(i64 %k2)\n%x0 = xor i64 %w0, %k2", 2)]
    [InlineData("%a0 = xor i64 %x, %k2\n%b0 = mul i64 %a0, %k2\n%w0 = call i64 @work(i64 %b0)\n%c0 = xor i64 %w0, %b0\n%d0 = sub i64 %w0, %k2\n%e0 = mul i64 %d0, %k2\n%x0 = add i64 %c0, %e0", 2)]
    [InlineData("%a0 = xor i64 %x, %k2\n%d0 = trunc i64 %y to i1\nbr i1 %d0, label %odd0, label %join0\nodd0:\n%b0 = mul i64 %a0, %k2\nbr label %join0\njoin0:\n%c0 = phi i64 [ %a0, %op0 ], [ %b0, %odd0 ]\n%x0 = add i64 %c0, %k2", 1)]
    [InlineData("%a0 = xor i64 %x, %k2\n%d0 = trunc i64 %y to i1\nbr i1 %d0, label %odd0, label %join0\nodd0:\n%b0 = call i64 @work(i64 %a0)\nbr label %join0\njoin0:\n%c0 = phi i64 [ %a0, %op0 ], [ %b0, %odd0 ]\n%x0 = add i64 %c0, %k2", 2)]
    [InlineData("store i64 %x, ptr %cells\n%c0 = getelementptr i64, ptr %cells, i64 1\nstore i64 %y, ptr %c0\n%x0 = load i64, ptr %cells", 1, 1400)]
    [InlineData("store i64 %x, ptr %cells\n%w0 = call i64 @work(i64 %y)\n%c0 = load i64, ptr %cells\n%x0 = add i64 %c0, %w0", 2, 1400)]
    public void WhatIsAtRestIsLoadedOnceUpToTheNextCall(string blocks, int loads, int limit = 20_000)
    {
        string source = Interpreter(Constants, more: 0);
        using var without = Build(source, AddressModel.Host, limit);
        using var program = Build(source.Replace("%op0 ]", blocks.Contains("join0:") ? "%join0 ]" : "%op0 ]").Replace("%x0 = add i64 %x, %o0", blocks), AddressModel.Host, limit);
        Assert.Equal(limit < 20_000, PartsOf(program).Length > 0);
        Assert.Equal(loads, LoadsOfRests(program) - LoadsOfRests(without));
    }

    /// <summary>
    /// An instruction in a method of its own that ends at many places, each with another constant for what changes: that is read where the part has it, and
    /// not from the local that the end of the function's own code has it in (<paramref name="isRead"/>: that reads each constant twice).
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Host, true)]
    [InlineData(AddressModel.Host, false)]
    [InlineData(AddressModel.Isolated, true)]
    public unsafe void APartThatIsLeftAtManyPlacesHandsOverConstants(AddressModel model, bool isRead)
    {
        const int Exits = 8;
        string exits(Func<int, string> of) => string.Concat(Enumerable.Range(0, Exits).Select(of));
        string source = Interpreter(Constants, more: 0)
            .Replace("%x0 = add i64 %x, %o0", exits(static i => $"""
                %v.{i} = call i64 @work(i64 %o0)
                %b.{i} = and i64 %v.{i}, 7
                %e.{i} = icmp eq i64 %b.{i}, 0
                br i1 %e.{i}, label %exit{i}, label %go{i}
                exit{i}:
                %left.{i} = call i64 @work(i64 {i})
                %next0.{i} = getelementptr i8, ptr %pc, i64 4
                br label %start
                go{i}:

                """) + "%x0 = add i64 %x, %o0")
            .Replace("[ %next0, %op0 ]", $"[ %next0, %go{Exits - 1} ]" + exits(static i => $", [ %next0.{i}, %exit{i} ]"))
            .Replace("[ %x0, %op0 ]", $"[ %x0, %go{Exits - 1} ]" + exits(static i => $", [ %k{i}, %exit{i} ]"))
            .Replace("[ %y, %op0 ]", $"[ %y, %go{Exits - 1} ]" + exits(static i => $", [ %y, %exit{i} ]"));
        if (isRead)
        {
            source = source.Replace("%r = mul i64 %y, 31", "%q.0 = add i64 %y, 0\n" + exits(static i => $"%c.{i} = xor i64 %q.{i}, %k{i}\n%q.{i + 1} = mul i64 %c.{i}, %k{i}\n") + $"%r = mul i64 %q.{Exits}, 31");
        }

        using var whole = Build(source, model, instructions: 20_000);
        using var program = Build(source, model, instructions: 1400);
        Assert.Empty(PartsOf(whole));
        Assert.NotEmpty(PartsOf(program));
        var random = new Random(3);
        int[] code = [.. Enumerable.Range(0, 200).Select(i => (i % 2 == 0 ? 0 : random.Next(20)) | (random.Next(1 << 20) << 8)), 255];
        long[] constants = [.. Enumerable.Range(0, Constants).Select(_ => random.NextInt64())];
        for (int length = 1; length < 200; length++)
        {
            int last = code[length];
            code[length] = 255;
            Assert.Equal((length, Run(whole)), (length, Run(program)));
            code[length] = last;
        }

        long Run(CompiledProgram of)
        {
            of.Call("begin");
            if (model == AddressModel.Host)
            {
                fixed (int* at = code)
                fixed (long* constant = constants)
                {
                    return of.Call<long>("run", (nint)at, 5L, (nint)constant);
                }
            }

            const long Code = 1 << 20, Constant = Code + 4096;
            MemoryMarshal.AsBytes(code.AsSpan()).CopyTo(of.Memory.GetSpan(Code, code.Length * sizeof(int)));
            MemoryMarshal.AsBytes(constants.AsSpan()).CopyTo(of.Memory.GetSpan(Constant, constants.Length * sizeof(long)));
            return of.Call<long>("run", Code, 5L, Constant);
        }
    }

    /// <summary>What is computed for the loop before it, and read there as well, is loaded only after a call.</summary>
    [Theory]
    [InlineData("%first = xor i64 %k0, %k1\n%second = mul i64 %first, %k0", 0)]
    [InlineData("%first = call i64 @work(i64 %k0)\n%second = mul i64 %first, %k0", 1)]
    public unsafe void WhatIsBeforeTheLoopReadsWhatItHasComputed(string before, int loads)
    {
        string source = Interpreter(Constants, more: 0);
        using var without = Build(source, AddressModel.Host, instructions: 20_000);
        using var program = Build(source.Replace("  br label %start\nstart:", $"{before}\n  br label %start\nstart:").Replace("%y = phi i64 [ 0, %entry ]", "%y = phi i64 [ %second, %entry ]"), AddressModel.Host, instructions: 20_000);
        Assert.Equal(loads, LoadsOfRests(program) - LoadsOfRests(without));

        int end = 255;
        long* constants = stackalloc long[Constants];
        (constants[0], constants[1]) = (100, 141);
        program.Call("begin");
        long first = loads == 0 ? 100 ^ 141 : new Worker().Work(100);
        Assert.Equal((first * 100 * 31) + 5, program.Call<long>("run", (nint)(&end), 5L, (nint)constants));
    }

    /// <summary>How many instructions load what is at rest. (Its place is written once; those of what is set aside are at each call that needs it.)</summary>
    private static int LoadsOfRests(CompiledProgram program)
    {
        var (written, read, _) = MethodCode.LocalsOf(program, "run");
        int[] rests = [.. PlacesOf(program).Where(place => written.Count(local => local == place) == 1)];
        return read.Count(rests.Contains);
    }

    /// <summary>
    /// A loop that begins with a constant of the interpreter's, after that has come to its end, has a local of its own: each constant's place
    /// in memory is written once.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public unsafe void ALoopAfterTheInterpreterIsNotInMemory(AddressModel model)
    {
        string source = Interpreter(Constants, more: 0).Replace("%r = mul i64 %y, 31", """
              br label %rest
            rest:
              %p = phi i64 [ %k0, %end ], [ %q, %rest ]
              %t = phi i64 [ %y, %end ], [ %u, %rest ]
              %v = mul i64 %t, 31
              %u = xor i64 %v, %p
              %q = add i64 %p, 16
              %again = icmp ult i64 %q, %k1
              br i1 %again, label %rest, label %after
            after:
              %r = add i64 %u, 0
            """);
        using var plain = Build(Interpreter(Constants, more: 0), model, instructions: 20_000);
        using var program = Build(source, model, instructions: 20_000);
        Assert.Equal(Once(plain), Once(program));
        Assert.True(Once(program) >= Constants);

        if (model == AddressModel.Host)
        {
            int end = 255;
            long* constants = stackalloc long[Constants];
            (constants[0], constants[1]) = (100, 141);
            long expected = 0;
            for (long p = 100; p < 141; p += 16)
            {
                expected = (expected * 31) ^ p;
            }

            Assert.Equal(expected + 5, program.Call<long>("run", (nint)(&end), 5L, (nint)constants));
        }

        static int Once(CompiledProgram program)
        {
            var (written, _, addressed) = MethodCode.LocalsOf(program, "run");
            return addressed.Count(place => written.Count(local => local == place) == 1);
        }
    }

    /// <summary>A pair, of which a later block takes the parts, is in no register.</summary>
    [Fact]
    public unsafe void APairThatIsNeededAfterTheSwitchIsNoValueOfTheLoop()
    {
        string source = Interpreter(Constants, more: 0)
            .Replace("define void @begin()", "declare { i64, i1 } @llvm.uadd.with.overflow.i64(i64, i64)\ndefine void @begin()")
            .Replace("  %this = load", "  %pair = call { i64, i1 } @llvm.uadd.with.overflow.i64(i64 %x, i64 1000)\n  %this = load")
            .Replace("%r = mul i64 %y, 31", "%r = extractvalue { i64, i1 } %pair, 0");
        using var program = Build(source, AddressModel.Host, instructions: 20_000);
        int end = 255;
        long* constants = stackalloc long[Constants];
        Assert.Equal(1010L, program.Call<long>("run", (nint)(&end), 5L, (nint)constants));
    }
}
