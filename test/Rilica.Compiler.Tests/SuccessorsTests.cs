using Rilica.Llvm;

namespace Rilica.Compiler.Tests;

public class SuccessorsTests
{
    [Fact]
    public void SuccessorListsKeepTheFirstEdgeToEachTarget()
    {
        var function = ModuleLoader.Load("""
            define void @f(i1 %p, i32 %i) {
            entry:
              br i1 %p, label %second, label %first
            first:
              br i1 %p, label %done, label %done
            second:
              switch i32 %i, label %first [ i32 1, label %done
                                            i32 2, label %first
                                            i32 3, label %done ]
            done:
              ret void
            }
            """u8, "edges.ll").Functions.Single();

        int[][] edges = Dominators.SuccessorsOf(function);
        Assert.Equal([2, 1], edges[0]);
        Assert.Equal([3], edges[1]);
        Assert.Equal([3, 1], edges[2]);
        Assert.Empty(edges[3]);
    }
}
