using System.Globalization;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Loads from a constant of another file (<c>ConstantsInPlace</c>): the number is in the code, for what may be known, and everything
/// computes with it what it does with a number that is loaded.
/// </summary>
public class ConstantsInPlaceTests
{
    private const string Target = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static CompiledProgram Build(string functions, string variables, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + functions), "code.ll"), ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + variables), "tables.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    private static int Loads(CompiledProgram program) => MethodCode.Of(program, "run").Count(static code => code.Name!.StartsWith("ldind", StringComparison.Ordinal));

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void ANumberOfAStructureIsInTheCode(AddressModel model)
    {
        using var program = Build("""
            %data = type { double, [2 x float], i32, i8, i16, i64 }
            @data = external hidden constant %data
            define double @run(double %x) {
              %a = load double, ptr @data
              %b = load float, ptr getelementptr inbounds (%data, ptr @data, i64 0, i32 1, i64 1)
              %p = getelementptr inbounds %data, ptr @data, i64 0, i32 2
              %c = load i32, ptr %p
              %q = getelementptr inbounds i8, ptr %p, i64 4
              %d = load i8, ptr %q
              %e = load i16, ptr getelementptr inbounds (i8, ptr @data, i64 22)
              %f = load i64, ptr getelementptr inbounds (%data, ptr @data, i64 0, i32 5)
              %b1 = fpext float %b to double
              %c1 = sitofp i32 %c to double
              %d1 = sitofp i8 %d to double
              %e1 = uitofp i16 %e to double
              %f1 = sitofp i64 %f to double
              %s0 = fmul double %x, %a
              %s1 = fadd double %s0, %b1
              %s2 = fadd double %s1, %c1
              %s3 = fadd double %s2, %d1
              %s4 = fadd double %s3, %e1
              %s5 = fadd double %s4, %f1
              ret double %s5
            }
            """, "@data = hidden constant { double, [2 x float], i32, i8, i16, i64 } { double 1.5, [2 x float] [float 7.0, float 0.25], i32 -1000, i8 -3, i16 -1, i64 -70000 }", model);
        Assert.Equal(0, Loads(program));
        Assert.Equal((3 * 1.5) + 0.25 - 1000 - 3 + 65535 - 70000, program.Call<double>("run", 3.0));
    }

    /// <summary>What stays a load, and what it gives.</summary>
    [Theory]
    [InlineData("global i64 5", "load i64, ptr @data", 5)]
    [InlineData("constant i64 5, section \"table\"", "load i64, ptr @data", 5)]
    [InlineData("constant i64 5", "load volatile i64, ptr @data", 5)]
    [InlineData("constant i64 5", "load atomic i64, ptr @data monotonic, align 8", 5)]
    [InlineData("constant [2 x i64] [i64 5, i64 6]", "load i64, ptr %p", 6)]
    // (numbers that take more than two instructions on Arm64)
    [InlineData("constant i64 1234567890123456789", "load i64, ptr @data", 1234567890123456789)]
    [InlineData("constant i64 281483566841856", "load i64, ptr @data", 281483566841856)]
    public void OtherLoadsStay(string variable, string load, long expected)
    {
        using var program = Build($$"""
            @data = external {{(variable.StartsWith("global", StringComparison.Ordinal) ? "global" : "constant")}} [2 x i64]
            define i64 @run(i64 %i) {
              %p = getelementptr i64, ptr @data, i64 %i
              %v = {{load}}
              ret i64 %v
            }
            """, "@data = " + variable);
        Assert.Equal(1, Loads(program));
        Assert.Equal(expected, program.Call<long>("run", 1L));
    }

    [Fact]
    public void WhatIsNoNumberStays()
    {
        // (a signaling one, whose bits a conversion would change)
        using var nan = Build("@data = external constant double\ndefine i64 @run() {\n  %v = load double, ptr @data\n  %b = bitcast double %v to i64\n  ret i64 %b\n}", "@data = constant double 0x7FF4000000000001");
        Assert.Equal(1, Loads(nan));
        Assert.Equal(0x7FF4000000000001, nan.Call<long>("run"));

        // An address, and a part of one, are known only when the program runs
        using var address = Build("""
            @data = external constant { i64, ptr, i64 }
            @other = external global i64
            define i64 @run() {
              %a = load i64, ptr getelementptr (i8, ptr @data, i64 8)
              %b = load i32, ptr getelementptr (i8, ptr @data, i64 12)
              %c = load i64, ptr getelementptr (i8, ptr @data, i64 16)
              %o = ptrtoint ptr @other to i64
              %h = lshr i64 %o, 32
              %b1 = zext i32 %b to i64
              %x = sub i64 %a, %o
              %y = sub i64 %b1, %h
              %z = or i64 %x, %y
              %r = add i64 %z, %c
              ret i64 %r
            }
            """, "@other = global i64 1\n@data = constant { i64, ptr, i64 } { i64 3, ptr @other, i64 77 }");
        Assert.Equal(2, Loads(address));
        Assert.Equal(77, address.Call<long>("run"));
    }

    /// <summary>A load that no run may reach, of what no variable has: it stays, whatever its offset is.</summary>
    [Theory]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(-1)]
    [InlineData(int.MaxValue + 1L)]
    [InlineData((1L << 32) + 8)]
    [InlineData(long.MaxValue)]
    [InlineData(long.MaxValue - 7)]
    [InlineData(long.MinValue)]
    public void ALoadBesideTheVariableStays(long offset)
    {
        using var program = Build($$"""
            @data = external constant [2 x i64]
            define i64 @run(i64 %i) {
              %c = icmp eq i64 %i, 0
              br i1 %c, label %never, label %end
            never:
              %p = getelementptr i8, ptr @data, i64 {{offset}}
              %v = load i64, ptr %p
              ret i64 %v
            end:
              ret i64 7
            }
            """, "@data = constant [2 x i64] [i64 5, i64 6]");
        Assert.Equal(1, Loads(program));
        Assert.Equal(7, program.Call<long>("run", 1L));
    }

    /// <summary>An operation of numbers that are all known, which LLVM leaves in no code of its own.</summary>
    [Fact]
    public void EveryOperationTakesNumbersThatAreKnown()
    {
        var functions = new StringBuilder();
        var variables = new StringBuilder();
        var calls = new List<string>();
        foreach (int bits in (int[])[8, 16, 32, 64])
        {
            string type = $"i{bits}";
            foreach (string name in (string[])["ctpop", "bswap", "umin", "smax", "usub.sat", "sadd.sat", "fshl"])
            {
                if (name != "bswap" || bits > 8)
                {
                    functions.AppendLine($"declare {type} @llvm.{name}.{type}({string.Join(", ", Enumerable.Repeat(type, name is "ctpop" or "bswap" ? 1 : name == "fshl" ? 3 : 2))})");
                }
            }

            functions.AppendLine($"declare {type} @llvm.ctlz.{type}({type}, i1)\ndeclare {type} @llvm.cttz.{type}({type}, i1)\ndeclare {type} @llvm.abs.{type}({type}, i1)");
            functions.AppendLine($"declare {{ {type}, i1 }} @llvm.sadd.with.overflow.{type}({type}, {type})\ndeclare {{ {type}, i1 }} @llvm.umul.with.overflow.{type}({type}, {type})");
            foreach (var (left, right) in ((long, long)[])[(100, 7), (-100, 7), (5, -3), (-1, 1), (0, 3), (-128, 5)])
            {
                string a = $"a{variables.Length}", b = $"b{variables.Length}";
                variables.AppendLine($"@{a} = KIND {type} {left}\n@{b} = KIND {type} {right}");
                functions.AppendLine($"@{a} = external KIND {type}\n@{b} = external KIND {type}");
                foreach (string operation in (string[])["add", "sub", "mul", "udiv", "sdiv", "urem", "srem", "and", "or", "xor"])
                {
                    Add(type, a, b, $"%r = {operation} {type} %a, %b", type);
                }

                foreach (string operation in (string[])["shl", "lshr", "ashr"])
                {
                    Add(type, a, b, $"%c = and {type} %b, {bits - 1}\n%r = {operation} {type} %a, %c", type);
                }

                foreach (string predicate in (string[])["eq", "ne", "ult", "ule", "ugt", "uge", "slt", "sle", "sgt", "sge"])
                {
                    Add(type, a, b, $"%r = icmp {predicate} {type} %a, %b", "i1");
                    Add(type, a, b, $"%c = icmp {predicate} {type} %a, %b\n%r = select i1 %c, {type} %b, {type} %a", type);
                    Add(type, a, b, $"%c = icmp {predicate} {type} %a, %b\nbr i1 %c, label %yes, label %no\nyes:\nbr label %no\nno:\n%r = phi {type} [ %a, %entry ], [ %b, %yes ]", type);
                }

                Add(type, a, b, $"switch {type} %a, label %no [ {type} 5, label %yes {type} -1, label %yes {type} 100, label %no ]\nyes:\nbr label %no\nno:\n%r = phi {type} [ %a, %entry ], [ %a, %entry ], [ %b, %yes ]", type);
                foreach (string call in (string[])["ctpop(#a)", "ctlz(#a, i1 false)", "cttz(#a, i1 false)", "abs(#a, i1 false)", "umin(#a, #b)", "smax(#a, #b)", "usub.sat(#a, #b)", "sadd.sat(#a, #b)", "fshl(#a, #b, #b)", "bswap(#a)"])
                {
                    if (bits > 8 || !call.StartsWith("bswap", StringComparison.Ordinal))
                    {
                        Add(type, a, b, $"%r = call {type} @llvm.{call.Replace("(", $".{type}(", StringComparison.Ordinal).Replace("#", type + " %", StringComparison.Ordinal)}", type);
                    }
                }

                foreach (string call in (string[])["sadd", "umul"])
                {
                    Add(type, a, b, $"%c = call {{ {type}, i1 }} @llvm.{call}.with.overflow.{type}({type} %a, {type} %b)\n%d = extractvalue {{ {type}, i1 }} %c, 0\n%e = extractvalue {{ {type}, i1 }} %c, 1\n%r = select i1 %e, {type} 9, {type} %d", type);
                }

                foreach (string real in (string[])["float", "double"])
                {
                    Add(type, a, b, $"%c = sitofp {type} %a to {real}\n%d = uitofp {type} %b to {real}\n%e = fcmp olt {real} %c, %d\n%r = zext i1 %e to i32", "i32");
                }

                if (bits < 64)
                {
                    Add(type, a, b, $"%c = sext {type} %a to i64\n%d = zext {type} %b to i64\n%r = xor i64 %c, %d", "i64");
                }
            }
        }

        foreach (string type in (string[])["float", "double"])
        {
            string word = type == "float" ? "i32" : "i64", suffix = type == "float" ? "f32" : "f64";
            functions.AppendLine($"declare {type} @llvm.sqrt.{suffix}({type})\ndeclare {type} @llvm.fabs.{suffix}({type})\ndeclare {type} @llvm.fmuladd.{suffix}({type}, {type}, {type})\ndeclare {type} @llvm.copysign.{suffix}({type}, {type})\ndeclare {type} @llvm.floor.{suffix}({type})");
            foreach (var (left, right) in ((double, double)[])[(1.5, -0.25), (-0.0, 0.0), (1e30, 3), (0, -7), (-2.5, -0.0)])
            {
                string a = $"a{variables.Length}", b = $"b{variables.Length}";
                string Text(double number) => $"0x{BitConverter.DoubleToInt64Bits((float)number):X16}";
                variables.AppendLine($"@{a} = KIND {type} {Text(left)}\n@{b} = KIND {type} {Text(right)}");
                functions.AppendLine($"@{a} = external KIND {type}\n@{b} = external KIND {type}");
                foreach (string operation in (string[])["fadd", "fsub", "fmul", "fdiv"])
                {
                    Add(type, a, b, $"%c = {operation} {type} %a, %b\n%r = bitcast {type} %c to {word}", word);
                }

                foreach (string call in (string[])["sqrt(#b)", "fabs(#a)", "fmuladd(#a, #b, #a)", "copysign(#a, #b)", "floor(#a)"])
                {
                    Add(type, a, b, $"%c = call {type} @llvm.{call.Replace("(", $".{suffix}(", StringComparison.Ordinal).Replace("#", type + " %", StringComparison.Ordinal)}\n%r = bitcast {type} %c to {word}", word);
                }

                foreach (string predicate in (string[])["oeq", "une", "olt", "ule", "ord", "uno"])
                {
                    Add(type, a, b, $"%r = fcmp {predicate} {type} %a, %b", "i1");
                }

                Add(type, a, b, $"%c = fneg {type} %a\n%d = {(type == "float" ? "fpext float %c to double" : "fadd double %c, %b")}\n%r = bitcast double %d to i64", "i64");
            }
        }

        using var known = Build(functions.Replace("KIND", "constant").ToString(), variables.ToString().Replace("KIND", "constant", StringComparison.Ordinal));
        using var loaded = Build(functions.ToString().Replace("constant", "global", StringComparison.Ordinal), variables.ToString().Replace("KIND", "global", StringComparison.Ordinal));
        Assert.InRange(calls.Count, 1000, 5000);
        foreach (string name in calls)
        {
            Assert.Equal((name, loaded.Call<long>(name)), (name, known.Call<long>(name)));
            Assert.DoesNotContain(MethodCode.Of(known, name), static code => code.Name!.StartsWith("ldind", StringComparison.Ordinal));
        }

        void Add(string type, string a, string b, string code, string result)
        {

            calls.Add(string.Create(CultureInfo.InvariantCulture, $"f{calls.Count}"));
            functions.AppendLine($"define i64 @{calls[^1]}() {{\nentry:\n%a = load {type}, ptr @{a}\n%b = load {type}, ptr @{b}\n{code}\n{(result == "i64" ? "ret i64 %r" : $"%result = zext {result} %r to i64\nret i64 %result")}\n}}");
        }
    }
}
