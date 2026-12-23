using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A program asks how much memory it has and asks for more (<c>memory.size</c>, <c>memory.grow</c>: what a C
/// library's allocator is built on), in pages of 64 KiB.
/// </summary>
public class MemoryGrowthTests
{
    private const long Page = 65536;

    private const string Source =
        """
        __SIZE_TYPE__ pages(void) { return __builtin_wasm_memory_size(0); }
        __SIZE_TYPE__ grow(__SIZE_TYPE__ delta) { return __builtin_wasm_memory_grow(0, delta); }
        int touch(__SIZE_TYPE__ address) { volatile char *p = (volatile char *)address; *p = 7; return *p; }
        """;

    [Theory]
    [InlineData(Clang.Triple, StateMode.Static)]
    [InlineData(Clang.Triple32, StateMode.Static)]
    [InlineData(Clang.Triple, StateMode.Instance)]
    [InlineData(Clang.Triple32, StateMode.Instance)]
    public void GrowsItsMemoryAsFarAsTheHostLetsIt(string triple, StateMode state)
    {
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            Triple = triple,
            MemorySize = 32 * Page,
            Compile = options => options.StateMode = state,
        });
        bool wide = triple == Clang.Triple;
        long Pages() => wide ? program.Call<long>("pages") : program.Call<int>("pages");
        long Grow(long delta) => wide ? program.Call<long>("grow", delta) : program.Call<int>("grow", (int)delta);
        int Touch(long address) => wide ? program.Call<int>("touch", address) : program.Call<int>("touch", (int)address);

        long first = program.Memory.Size / Page;
        Assert.Equal(first, Pages());

        // A memory is as large as its host made it, until the host says how far it may grow
        Assert.Equal(-1, Grow(1));
        Assert.Equal(first, Grow(0));

        program.Memory.Maximum = (first + 8) * Page;
        Assert.Equal(first, Grow(4));
        Assert.Equal(first + 4, Pages());
        Assert.Equal((first + 4) * Page, program.Memory.Size);
        Assert.Equal(7, Touch((first + 4) * Page - 1));

        Assert.Equal(-1, Grow(5));
        Assert.Equal(first + 4, Grow(4));
        Assert.Equal(first + 8, Pages());
    }

    [Fact]
    public void AnotherInstanceOnTheSameMemorySeesItGrow()
    {
        using var program = CompiledProgram.Build(Source, new CompiledProgram.Options
        {
            MemorySize = 32 * Page,
            Compile = options => options.StateMode = StateMode.Instance,
        });
        object second = program.Attach();
        long first = program.Memory.Size / Page;
        program.Memory.Maximum = (first + 8) * Page;
        Assert.Equal(first, program.Call<long>("grow", 8L));
        Assert.Equal(first + 8, program.CallOn<long>(second, "pages"));
    }
}
