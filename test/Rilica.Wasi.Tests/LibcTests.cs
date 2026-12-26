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
    public void GoesBackToWhereItCalledSetjmp()
    {
        // The library's header asks for the instructions of exceptions, and its functions are in a library of their own
        // that is made of them. Neither is used: the linker makes the functions that the program names.
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <setjmp.h>
            #include <stdio.h>
            #include <stdlib.h>

            static jmp_buf place;

            static int compare(const void *a, const void *b)
            {
                if (*(const int *)a == 13 || *(const int *)b == 13) longjmp(place, 13);
                return *(const int *)a - *(const int *)b;
            }

            static void deep(int depth)
            {
                volatile char pad[64];
                pad[depth % 64] = 1;
                if (depth == 0) longjmp(place, 7);
                deep(depth - 1);
                pad[0]++;
            }

            int main(void)
            {
                volatile int round = 0;
                int value = setjmp(place);
                printf("%d:%d ", round, value);
                round = round + 1;
                if (round == 1) deep(100);
                if (round == 2) {
                    int numbers[] = { 5, 3, 13, 1 };
                    qsort(numbers, 4, sizeof(int), compare);
                }
                puts("done");
                return round;
            }
            """,
            "-mexception-handling");

        Assert.Equal(3, program.Run());
        Assert.Equal("0:0 1:7 2:13 done\n", program.Output);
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
    public void RunsWhatIsRegisteredForTheProgramsEnd()
    {
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <stdlib.h>

            int __cxa_atexit(void (*function)(void *), void *argument, void *dso);

            static void last(void) { puts("registered first, run last"); }
            static void numbered(void *argument) { printf("%d ", (int)(long)argument); }
            static void late(void) { puts("registered while the others ran"); }
            static void middle(void) { printf("\n"); atexit(late); }

            int main(void)
            {
                atexit(last);
                atexit(middle);

                // More of them than the library has room for without the heap
                for (long i = 1; i <= 40; i++) __cxa_atexit(numbered, (void *)i, 0);
                printf("main returns\n");
                return 5;
            }
            """);

        Assert.Equal(5, program.Run());
        Assert.Equal(
            "main returns\n" + string.Concat(Enumerable.Range(1, 40).Reverse().Select(static n => $"{n} "))
            + "\nregistered while the others ran\nregistered first, run last\n",
            program.Output);
    }

    [Fact]
    public void RunsWhatIsRegisteredWhenExitIsCalledAndNotWhenTheProgramIsLeftAtOnce()
    {
        const string Source =
            """
            #include <stdio.h>
            #include <stdlib.h>

            static void bye(void) { puts("bye"); }
            static void leave(int at_once) { if (at_once) _Exit(3); else exit(7); }

            int main(int argc, char **argv)
            {
                atexit(bye);
                fputs("leaving\n", stderr);
                leave(argc > 1);
                return 0;
            }
            """;

        using (var program = WasiProgram.BuildWithLibc(Source))
        {
            Assert.Equal(7, program.Run());
            Assert.Equal("bye\n", program.Output);
            Assert.Equal("leaving\n", program.Error);
        }

        using (var program = WasiProgram.BuildWithLibc(Source))
        {
            program.Host.Arguments.Add("at once");
            Assert.Equal(3, program.Run());
            Assert.Equal("", program.Output);
        }
    }

    [Fact]
    public void MakesTheStaticObjectsOfCxxAndDestroysThemAtTheEnd()
    {
        using var program = WasiProgram.BuildCxxWithLibc(
            """
            #include <cstdio>

            struct Named
            {
                const char *name;
                explicit Named(const char *n) : name(n) { std::printf("%s is made\n", name); }
                ~Named() { std::printf("%s is gone\n", name); }
            };

            static Named first("first");
            static Named second("second");

            int main()
            {
                std::puts("main runs");
                return 0;
            }
            """);

        Assert.Equal(0, program.Run());
        Assert.Equal("first is made\nsecond is made\nmain runs\nsecond is gone\nfirst is gone\n", program.Output);
    }

    [Fact]
    public void RunsAProgramOfCxxWithItsLibrary()
    {
        // libc++ and libc++abi are archives of bitcode too, before the C library: containers and strings on the
        // heap, classes with virtual functions, a static object in a function (made where it is first come to),
        // streams, and the destructors of what is static at the end, the last made first
        using var program = WasiProgram.BuildCxxWithLibc(
            """
            #include <algorithm>
            #include <cstdio>
            #include <iomanip>
            #include <iostream>
            #include <map>
            #include <memory>
            #include <numeric>
            #include <sstream>
            #include <string>
            #include <vector>

            struct Shape
            {
                virtual ~Shape() { std::printf("a shape of area %.2f is gone\n", area()); }
                virtual double area() const { return 0; }
                virtual const char *name() const = 0;
            };

            struct Square : Shape
            {
                double side;
                explicit Square(double s) : side(s) {}
                double area() const override { return side * side; }
                const char *name() const override { return "square"; }
            };

            struct Circle : Shape
            {
                double radius;
                explicit Circle(double r) : radius(r) {}
                double area() const override { return 3.14159265358979 * radius * radius; }
                const char *name() const override { return "circle"; }
            };

            static std::map<std::string, int> counts;

            struct Report
            {
                ~Report()
                {
                    for (const auto &[word, count] : counts) std::printf("%s: %d\n", word.c_str(), count);
                }
            };

            static Report report;

            template <typename T>
            T twice(T value) { return value + value; }

            int main(int argc, char **argv)
            {
                static std::vector<std::unique_ptr<Shape>> shapes;
                shapes.push_back(std::make_unique<Square>(2));
                shapes.push_back(std::make_unique<Circle>(1));
                shapes.push_back(std::make_unique<Square>(0.5));
                std::sort(shapes.begin(), shapes.end(), [](const auto &a, const auto &b) { return a->area() < b->area(); });
                for (const auto &shape : shapes) std::printf("%s %.3f\n", shape->name(), shape->area());

                std::string text = "the quick brown fox jumps over the lazy dog and the cat";
                std::size_t start = 0;
                while (start < text.size())
                {
                    std::size_t end = text.find(' ', start);
                    if (end == std::string::npos) end = text.size();
                    counts[text.substr(start, end - start)]++;
                    start = end + 1;
                }

                std::vector<int> numbers(10);
                std::iota(numbers.begin(), numbers.end(), 1);
                int sum = std::accumulate(numbers.begin(), numbers.end(), 0);
                std::string joined = twice(std::string("ab")) + std::to_string(twice(sum)) + std::to_string(argc);
                std::printf("%s %zu words\n", joined.c_str(), counts.size());

                std::ostringstream line;
                line << "pi is about " << std::fixed << std::setprecision(4) << 3.14159265 << " and " << std::hex << 255;
                std::cout << line.str() << std::endl;
                std::istringstream input("12 30");
                int a = 0, b = 0;
                input >> a >> b;
                std::cout << a + b << "\n";
                return 0;
            }
            """,
            "libc++.a",
            "libc++abi.a");

        Assert.Equal(0, program.Run());
        Assert.Equal(
            """
            square 0.250
            circle 3.142
            square 4.000
            abab1101 10 words
            pi is about 3.1416 and ff
            42
            a shape of area 0.00 is gone
            a shape of area 0.00 is gone
            a shape of area 0.00 is gone
            and: 1
            brown: 1
            cat: 1
            dog: 1
            fox: 1
            jumps: 1
            lazy: 1
            over: 1
            quick: 1
            the: 3

            """,
            program.Output);
    }

    [Fact]
    public void LetsOthersRun()
    {
        // (the library declares the import without a prototype)
        using var program = WasiProgram.BuildWithLibc("#include <sched.h>\nint main(void) { return sched_yield() + 3; }");
        Assert.Equal(3, program.Run());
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
                printf("\n%s %s %.3f\n", getenv("GREETING"), date, strtod("2.5e3", NULL));
                return 0;
            }
            """);
        program.Host.StandardInput = new MemoryStream("ccc\na\nbb\n"u8.ToArray());
        program.Host.EnvironmentVariables["GREETING"] = "hi";
        program.Host.TimeProvider = new FixedTime(new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero));

        Assert.Equal(0, program.Run());
        Assert.Equal("a bb ccc \nhi 2026-12-23 01:02:03 2500.000\n", program.Output);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void CallsTheLibrarysOwnFunctionsOfMath()
    {
        // A compiler makes intrinsics of these calls, and the library's functions are what they call again: the
        // digits are the library's, the same on every host
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <math.h>
            #include <stdio.h>

            int main(int argc, char **argv)
            {
                double x = argc, y = argc + 1;
                printf("%.17g %.17g %.17g\n", sin(x), cos(x), tan(x));
                printf("%.17g %.17g %.17g\n", exp(x), log(y), pow(y, 0.3));
                printf("%.17g %.17g %.17g\n", atan2(x, y), cbrt(y), hypot(x, y));
                printf("%.9g %.9g %.9g\n", sinf(x), expf(x), powf(y, 0.3f));
                printf("%.17g %.17g %.17g %ld\n", sqrt(y), fma(x, y, 0.5), ldexp(x, 10), lround(2.5 * x));
                return 0;
            }
            """,
            "-O2");

        Assert.Equal(0, program.Run());
        Assert.Equal(
            """
            0.8414709848078965 0.54030230586813977 1.5574077246549023
            2.7182818284590451 0.69314718055994529 1.2311444133449163
            0.46364760900080609 1.2599210498948732 2.2360679774997898
            0.841470957 2.71828175 1.23114443
            1.4142135623730951 2.5 1024 3

            """,
            program.Output);
        Assert.True(program.Program.Linked.Definitions.ContainsKey("sin"));
        Assert.True(program.Program.Linked.Definitions.ContainsKey("powf"));
    }

    [Fact]
    public void PrintsAndReadsLongDoubles()
    {
        // The printf and the scanf of long doubles are a library of their own, before the C library
        using var program = WasiProgram.BuildWithLibc(
            """
            #include <math.h>
            #include <stdio.h>
            #include <stdlib.h>

            int main(int argc, char **argv)
            {
                long double one = argc;
                long double third = one / 3;
                printf("%.36Lf\n%.33Lf\n", third, sqrtl(one + one));
                printf("%Lg %Le %.3La\n", 1e4000L * one, -third, one);
                long double parsed = strtold("3.14159265358979323846264338327950288", NULL);
                printf("%.34Lf %d\n", parsed, parsed == 3.14159265358979323846264338327950288L);
                long double scanned = 0;
                sscanf("-1.5e-4000", "%Lf", &scanned);
                printf("%Lg %d\n", scanned, scanned == -1.5e-4000L);
                printf("%.30Lf %.30Lf\n", sinl(one), cosl(one));
                printf("%.3f %d %Lg\n", strtod("2.5e3", NULL), (int)lrintl(floorl(-2.5L * one) + roundl(2.5L * one)), fmodl(10 * one, third));
                return 0;
            }
            """,
            ["libc-printscan-long-double.a"],
            ["-O2"]);

        Assert.Equal(0, program.Run());
        Assert.Equal(
            """
            0.333333333333333333333333333333333317
            1.414213562373095048801688724209698
            1e+4000 -3.333333e-01 0x1.000p+0
            3.1415926535897932384626433832795028 1
            -1.5e-4000 1
            0.841470984807896506652502321630 0.540302305868139717400936607443
            2500.000 0 4.81482e-34

            """,
            program.Output);
    }
}
