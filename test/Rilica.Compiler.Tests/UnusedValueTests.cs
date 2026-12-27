using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// An instruction whose value nothing uses is not emitted, and what it was computed from is still there where it does
/// more than compute a value: a call, a volatile load, an atomic one. The conformance program <c>unused.c</c> has the
/// calls that C makes so; these are the loads, which no program can count, and what C has no words for.
/// </summary>
public class UnusedValueTests
{
    private const string Functions =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        @calls = global i32 0
        @word = global i32 5

        define i32 @called() {
          %before = load i32, ptr @calls
          %after = add i32 %before, 1
          store i32 %after, ptr @calls
          ret i32 %after
        }

        define i1 @asked() {
          %calls = call i32 @called()
          %odd = trunc i32 %calls to i1
          ret i1 %odd
        }

        define i32 @of_a_call() {
          %value = call i32 @called()
          %unused = or i32 %value, 0
          %calls = load i32, ptr @calls
          ret i32 %calls
        }

        define i32 @of_a_call_through_others() {
          %value = call i32 @called()
          %more = add i32 %value, 1
          %wide = zext i32 %more to i64
          %unused = mul i64 %wide, 3
          %calls = load i32, ptr @calls
          ret i32 %calls
        }

        ; Both ways are one: nothing asks the condition
        define i32 @of_a_branch_to_one_block() {
          %condition = call i1 @asked()
          br i1 %condition, label %next, label %next
        next:
          %calls = load i32, ptr @calls
          ret i32 %calls
        }

        define i32 @of_a_branch_through_others() {
          %value = call i32 @called()
          %condition = icmp eq i32 %value, 3
          br i1 %condition, label %next, label %next
        next:
          %calls = load i32, ptr @calls
          ret i32 %calls
        }

        ; What is expected of a value is not needed for it
        define i32 @of_what_is_expected(i32 %value) {
          %expected = call i32 @called()
          %same = call i32 @llvm.expect.i32(i32 %value, i32 %expected)
          ret i32 %same
        }

        ; The number of a structure's field may be a vector with the same number throughout. The last index is one of numbers, and
        ; then one of elements that have no size
        define i64 @of_fields_of_vectors() {
          %index = call i32 @called()
          %places = getelementptr { i32, [8 x i32] }, ptr @word, i64 0, <2 x i32> <i32 1, i32 1>, i32 %index
          %place = extractelement <2 x ptr> %places, i32 1
          %to = ptrtoint ptr %place to i64
          %distance = sub i64 %to, ptrtoint (ptr @word to i64)
          ret i64 %distance
        }

        define i64 @of_fields_of_no_size() {
          %index = call i32 @called()
          %places = getelementptr { [8 x {}], i32 }, ptr @word, i64 0, <2 x i32> zeroinitializer, i32 %index
          %place = extractelement <2 x ptr> %places, i32 1
          %to = ptrtoint ptr %place to i64
          %distance = sub i64 %to, ptrtoint (ptr @word to i64)
          ret i64 %distance
        }

        define void @of_a_volatile_load() {
          %value = load volatile i32, ptr @word
          %more = add i32 %value, 1
          %unused = icmp eq i32 %more, 3
          ret void
        }

        define void @of_an_atomic_load() {
          %value = load atomic i32, ptr @word acquire, align 4
          %more = add i32 %value, 1
          %unused = icmp eq i32 %more, 3
          ret void
        }

        define void @a_volatile_load() {
          %unused = load volatile i32, ptr @word
          ret void
        }

        define void @an_atomic_load() {
          %unused = load atomic i32, ptr @word acquire, align 4
          ret void
        }

        define void @a_relaxed_load() {
          %unused = load atomic i32, ptr @word monotonic, align 4
          ret void
        }

        ; Nothing here does more than compute its value
        define i32 @of_nothing_but_values(ptr %from, i32 %value) {
          %loaded = load i32, ptr %from
          %more = add i32 %loaded, %value
          %swapped = call i32 @llvm.bswap.i32(i32 %more)
          %unused = icmp eq i32 %swapped, 3
          ret i32 %value
        }

        declare i32 @llvm.bswap.i32(i32)
        declare i32 @llvm.expect.i32(i32, i32)
        """;

    private static CompiledProgram Build(AddressModel model) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Functions), "unused.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
        });

    public static TheoryData<string, AddressModel> Models(params string[] functions)
    {
        var data = new TheoryData<string, AddressModel>();
        foreach (string function in functions)
        {
            data.Add(function, AddressModel.Isolated);
            data.Add(function, AddressModel.Host);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Models), new object[] { new[] { "of_a_call", "of_a_call_through_others", "of_a_branch_to_one_block", "of_a_branch_through_others" } })]
    public void ACallIsMadeWhoseValueIsNotNeeded(string function, AddressModel model)
    {
        using var program = Build(model);
        Assert.Equal(1, program.Call<int>(function));
        Assert.Equal(2, program.Call<int>(function));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void ACallIsMadeForWhatIsExpectedOfAValue(AddressModel model)
    {
        using var program = Build(model);
        Assert.Equal(40, program.Call<int>("of_what_is_expected", 40));
        Assert.Equal(2, program.Call<int>("called"));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void ACallIsMadeForAnIndexAfterAFieldOfSeveralPointers(AddressModel model)
    {
        using var program = Build(model);
        Assert.Equal(4 + (1 * 4), program.Call<long>("of_fields_of_vectors"));
        Assert.Equal(2, program.Call<int>("called"));
        Assert.Equal(0, program.Call<long>("of_fields_of_no_size"));
        Assert.Equal(4, program.Call<int>("called"));
    }

    [Theory]
    [MemberData(nameof(Models), new object[] { new[] { "of_a_volatile_load", "of_an_atomic_load", "a_volatile_load", "an_atomic_load", "a_relaxed_load" } })]
    public void ALoadThatIsAnEventOfItsOwnIsMade(string function, AddressModel model)
    {
        using var program = Build(model);
        Assert.Single(MethodCode.Of(program, function), static op => op == OpCodes.Volatile);
        program.Call(function);
    }

    /// <summary>
    /// The JIT makes a plain load of a volatile one whose value is dropped, on a processor where the two differ: the order
    /// that an atomic one asks for is a barrier after it. A volatile load of C has no order to keep.
    /// </summary>
    [Theory]
    [InlineData("an_atomic_load", true)]
    [InlineData("of_an_atomic_load", true)]
    [InlineData("a_relaxed_load", false)]
    [InlineData("a_volatile_load", false)]
    public void LoadsAfterAnAtomicOneThatNothingUsesStayAfterIt(string function, bool hasOrder)
    {
        using var program = Build(AddressModel.Host);
        Assert.Equal(hasOrder ? ["ReadBarrier"] : [], MethodCode.CallsOf(program, function));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void WhatOnlyComputesAValueThatNothingUsesIsNoCode(AddressModel model)
    {
        using var program = Build(model);
        Assert.Equal([OpCodes.Ldarg_1, OpCodes.Ret], MethodCode.Of(program, "of_nothing_but_values"));
    }
}
