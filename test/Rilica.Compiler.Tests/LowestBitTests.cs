using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A number without its lowest bit, and a mask up to that bit: x64 has an instruction for each (<c>blsr</c>, <c>blsmsk</c>), which the JIT makes of
/// <c>x &amp; (x - 1)</c> and <c>x ^ (x - 1)</c> only if the number comes first. LLVM has it last.
/// </summary>
public class LowestBitTests
{
    [Theory]
    [InlineData("and", "%less, %x")]
    [InlineData("and", "%x, %less")]
    [InlineData("xor", "%less, %x")]
    [InlineData("xor", "%x, %less")]
    public void TheNumberIsInFrontOfTheOneLess(string op, string operands)
    {
        foreach (int bits in (int[])[32, 64])
        {
            using var program = CompiledProgram.Build(
                [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"
                define i{{bits}} @run(i{{bits}} %x) {
                  %less = add i{{bits}} %x, -1
                  %r = {{op}} i{{bits}} {{operands}}
                  ret i{{bits}} %r
                }
                """), "lowest.ll")],
                new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
            var code = MethodCode.Of(program, "run");
            int at = Array.IndexOf(code, op == "and" ? OpCodes.And : OpCodes.Xor);
            Assert.Equal(OpCodes.Add, code[at - 1]);
            foreach (long x in (long[])[0, 1, 2, 12, -1, long.MinValue, int.MinValue, 0x123450000])
            {
                if (bits == 32)
                {
                    int number = (int)x;
                    Assert.Equal(op == "and" ? number & (number - 1) : number ^ (number - 1), program.Call<int>("run", number));
                }
                else
                {
                    Assert.Equal(op == "and" ? x & (x - 1) : x ^ (x - 1), program.Call<long>("run", x));
                }
            }
        }
    }
}
