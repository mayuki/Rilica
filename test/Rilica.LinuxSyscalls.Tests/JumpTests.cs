using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// <c>setjmp</c> and <c>longjmp</c> of a program with musl, whose library has neither: its header declares them, and the
/// toolkit makes them.
/// </summary>
public sealed class JumpTests
{
    private const string Program =
        """
        #define _GNU_SOURCE
        #include <setjmp.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>

        static BUFFER top;
        static int reached;

        static void descend(int depth)
        {
            char line[64];
            snprintf(line, sizeof line, "depth %d", depth);
            if (depth == 5) {
                reached = depth;
                JUMP(top, (int)strlen(line));
            }
            descend(depth + 1);
        }

        // (out of a function of the library, which called this one)
        static int compare(const void *a, const void *b)
        {
            int x = *(const int *)a, y = *(const int *)b;
            if (x == 13 || y == 13) JUMP(top, 13);
            return (x > y) - (x < y);
        }

        int main(void)
        {
            volatile int stage = 0;
            int numbers[] = { 5, 3, 9, 13, 1, 7 };
            int result = SET(top);
            printf("%d:%d ", stage, result);
            if (stage == 0) {
                stage = 1;
                descend(0);
            }
            if (stage == 1) {
                stage = 2;
                qsort(numbers, 6, sizeof numbers[0], compare);
            }
            if (stage == 2) {
                char *text = malloc(100);
                stage = 3;
                strcpy(text, "done");
                printf("%s ", text);
                free(text);
                JUMP(top, 0);
            }
            printf("end %d\n", reached);
            return 0;
        }
        """;

    [Theory]
    [InlineData(AddressModel.Isolated, "jmp_buf", "setjmp(b)", "longjmp")]
    [InlineData(AddressModel.Host, "jmp_buf", "setjmp(b)", "longjmp")]
    [InlineData(AddressModel.Isolated, "jmp_buf", "_setjmp(b)", "_longjmp")]
    [InlineData(AddressModel.Host, "jmp_buf", "_setjmp(b)", "_longjmp")]
    [InlineData(AddressModel.Isolated, "sigjmp_buf", "sigsetjmp(b,1)", "siglongjmp")]
    [InlineData(AddressModel.Host, "sigjmp_buf", "sigsetjmp(b,0)", "siglongjmp")]
    public void AProgramGoesBackToWhereItCalledSetjmp(AddressModel model, string buffer, string set, string jump)
    {
        using var program = LinuxProgram.BuildWithLibc(Program, model, $"-DBUFFER={buffer}", $"-DSET(b)={set}", $"-DJUMP={jump}");

        Assert.Empty(program.Warnings);
        Assert.Equal(0, program.Run());
        Assert.Equal("0:0 1:7 2:13 done 3:1 end 5\n", program.Output);
        Assert.Equal("", program.Error);
    }
}
