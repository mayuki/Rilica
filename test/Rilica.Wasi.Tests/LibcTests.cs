namespace Rilica.Wasi.Tests;

/// <summary>
/// Whole C programs with a C library (wasi-libc as bitcode, linked and compiled with the program): what they print
/// and how they end. They need the sysroot of wasi-sdk, and are skipped without it.
/// </summary>
public sealed class LibcTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-wasi-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void RunsAProgramThatPrints()
    {
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <math.h>

            int main(int argc, char **argv)
            {
                printf("hello, %s! %d arguments, pi is about %.6f\n", argc > 1 ? argv[1] : "world", argc, 4 * atan(1.0));
                printf("%5d|%-5s|%05.1f|%x|%lld|%e|%g\n", 42, "ab", 3.14159, 255, 1234567890123LL, 12345.678, 0.0001);
                fprintf(stderr, "to the error\n");

                char *copy = malloc(32);
                strcpy(copy, "the heap works");
                puts(copy);
                free(copy);
                return argc == 3 ? 0 : 1;
            }
            """);
        program.Host.Arguments.AddRange(["Rilica", "again"]);

        Assert.Equal(0, program.Run());
        Assert.Equal(
            "hello, Rilica! 3 arguments, pi is about 3.141593\n   42|ab   |003.1|ff|1234567890123|1.234568e+04|0.0001\nthe heap works\n",
            program.Output);
        Assert.Equal("to the error\n", program.Error);
    }

    [Fact]
    public void EndsWithWhatMainReturnsOrExitIsGiven()
    {
        using (var program = WasiProgram.BuildWithLibc("int main(void) { return 3; }"))
        {
            Assert.Equal(3, program.Run());
        }

        using (var program = WasiProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <stdlib.h>
            int main(void) { printf("not yet flushed"); exit(4); }
            """))
        {
            // What the library still held of the output is written when the program exits
            Assert.Equal(4, program.Run());
            Assert.Equal("not yet flushed", program.Output);
        }
    }

    [Fact]
    public void AllocatesMoreMemoryThanItBeganWith()
    {
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>

            int main(void)
            {
                // 48 MiB in blocks that are all written to and kept
                enum { Blocks = 48, Size = 1 << 20 };
                static unsigned char *blocks[Blocks];
                unsigned long sum = 0;
                for (int i = 0; i < Blocks; i++)
                {
                    blocks[i] = malloc(Size);
                    if (!blocks[i]) { printf("no memory at block %d\n", i); return 1; }
                    memset(blocks[i], i + 1, Size);
                }

                for (int i = 0; i < Blocks; i++) { sum += blocks[i][0] + blocks[i][Size - 1]; free(blocks[i]); }
                printf("%lu\n", sum);
                return 0;
            }
            """);
        long before = program.Program.Memory.Size;

        Assert.Equal(0, program.Run());
        Assert.Equal("2352\n", program.Output);
        Assert.True(program.Program.Memory.Size >= before + (48 << 20));
    }

    [Fact]
    public void ReadsAndWritesFilesThroughStdio()
    {
        File.WriteAllText(Path.Combine(_directory, "input.txt"), "3 4\n10 20\n");
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <dirent.h>
            #include <errno.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>

            int main(void)
            {
                FILE *input = fopen("/work/input.txt", "r");
                if (!input) { perror("input"); return 1; }
                mkdir("/work/out", 0777);
                FILE *output = fopen("/work/out/sums.tmp", "w");
                if (!output) { perror("output"); return 2; }
                int a, b;
                while (fscanf(input, "%d %d", &a, &b) == 2) fprintf(output, "%d\n", a + b);
                fclose(input);
                fclose(output);
                if (rename("/work/out/sums.tmp", "/work/out/sums.txt") != 0) { perror("rename"); return 3; }

                struct stat information;
                if (stat("/work/out/sums.txt", &information) != 0) return 4;
                printf("%d bytes, a %s\n", (int)information.st_size, S_ISREG(information.st_mode) ? "file" : "something else");

                DIR *directory = opendir("/work");
                for (struct dirent *entry; (entry = readdir(directory)) != NULL;)
                    if (entry->d_name[0] != '.') printf("%s%s\n", entry->d_name, entry->d_type == DT_DIR ? "/" : "");
                closedir(directory);

                if (fopen("/work/missing.txt", "r") == NULL) printf("missing: %s\n", strerror(errno));
                return unlink("/work/input.txt");
            }
            """);
        program.Host.Preopen("/work", _directory);

        Assert.Equal(0, program.Run());
        Assert.Equal("", program.Error);
        Assert.Equal("5 bytes, a file\ninput.txt\nout/\nmissing: No such file or directory\n", program.Output);
        Assert.Equal("7\n30\n", File.ReadAllText(Path.Combine(_directory, "out", "sums.txt")));
        Assert.False(File.Exists(Path.Combine(_directory, "input.txt")));
    }

    [Fact]
    public void ReadsItsInputItsEnvironmentAndTheTime()
    {
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <time.h>

            static int by_length(const void *a, const void *b) { return (int)strlen(*(char *const *)a) - (int)strlen(*(char *const *)b); }

            int main(void)
            {
                static char lines[8][32];
                char *sorted[8];
                int count = 0;
                while (count < 8 && fgets(lines[count], sizeof lines[count], stdin)) { lines[count][strcspn(lines[count], "\n")] = 0; sorted[count] = lines[count]; count++; }
                qsort(sorted, count, sizeof *sorted, by_length);
                for (int i = 0; i < count; i++) printf("%s ", sorted[i]);

                time_t now = time(NULL);
                struct tm *utc = gmtime(&now);
                char date[32];
                strftime(date, sizeof date, "%Y-%m-%d %H:%M:%S", utc);
                printf("\n%s %s\n", getenv("GREETING"), date);
                return 0;
            }
            """);
        program.Host.StandardInput = new MemoryStream("ccc\na\nbb\n"u8.ToArray());
        program.Host.EnvironmentVariables["GREETING"] = "hi";
        program.Host.TimeProvider = new FixedTime(new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero));

        Assert.Equal(0, program.Run());
        Assert.Equal("a bb ccc \nhi 2026-12-23 01:02:03\n", program.Output);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
