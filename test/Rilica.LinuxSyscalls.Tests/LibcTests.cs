using System.Globalization;
using System.Text;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Whole C programs with a C library (musl as bitcode, linked and compiled with the program): what they print and how
/// they end, whichever memory they have. They need the sysroot that <c>eng/musl/build.sh</c> builds, and are skipped
/// without it.
/// </summary>
public abstract class LibcTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-musl-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>Builds and runs a program that is to end with 0 and make no system call the host does not have, and returns what it printed.</summary>
    private string Run(string source, params string[] clangOptions)
    {
        using var program = LinuxProgram.BuildWithLibc(source, model, clangOptions);
        int code = program.Run();
        Assert.Equal("", program.Error);
        Assert.Empty(program.Logged);
        Assert.Equal(0, code);
        return program.Output;
    }

    [Fact]
    public void PrintsIntegersAndStrings() => Assert.Equal(
        "hello, world: 42 -7 4294967295 ff 0X1F 017\n" +
        "   42|42   |00042|+42|1234567890123|-9223372036854775808|18446744073709551615\n" +
        "        ab|ab        |abc|c|%|(nil)|-1 200 -3\n",
        Run(
            """
            #include <stdio.h>
            #include <limits.h>
            int main(void)
            {
                printf("hello, %s: %d %i %u %x %#X %#o\n", "world", 42, -7, 4294967295u, 255, 31, 15);
                printf("%5d|%-5d|%05d|%+d|%lld|%ld|%llu\n", 42, 42, 42, 42, 1234567890123LL, LONG_MIN, ULLONG_MAX);
                printf("%*s|%-10s|%.3s|%c|%%|%s|%hhd %hhu %hd\n", 10, "ab", "ab", "abcdef", 'c', "(nil)", 255, 200, 65533);
                return 0;
            }
            """));

    /// <summary>The functions for strings that look at whole vectors here (<c>eng/musl/src/string</c>), against what C says of each byte.</summary>
    [Fact]
    public void FindsComparesAndCopiesStrings() => Assert.Equal(
        "done\n",
        Run(
            """
            #define _GNU_SOURCE
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            static char a[700], b[700], c[700], d[700];
            static unsigned seed = 1;
            static unsigned some(unsigned n) { seed = seed * 1103515245 + 12345; return (seed >> 16) % n; }
            static void fail(const char *name) { printf("%s\n", name); exit(1); }
            static int sign(int x) { return (x > 0) - (x < 0); }
            #define IS(name, one, other) do { if ((one) != (other)) fail(name); } while (0)
            #define SAME(name) do { if (memcmp(c, d, sizeof c)) fail(name); } while (0)
            #define FILL() do { memset(c, '#', sizeof c); memset(d, '#', sizeof d); } while (0)
            int main(void)
            {
                for (int round = 0; round < 20000; round++) {
                    /* Few letters, so that they are met often, and bytes above 127 */
                    int n = round & 1 ? some(20) : some(300), from = some(40), to = some(40), at, last;
                    char *s = a + from, *t = b + to, x = some(4) ? "xy\xFF"[some(3)] : 0;
                    for (int i = 0; i < n; i++) s[i] = t[i] = some(8) ? 'a' + some(3) : "xy\xFF"[some(3)];
                    s[n] = t[n] = 0;
                    if (n && some(3)) t[some(n)] = some(5) ? "abx\xFF"[some(4)] : 0;
                    size_t m = some(3) ? some(n + 10) : (size_t)-1, k = m < n ? m : n;
                    IS("strlen", strlen(s), n);
                    IS("strnlen", strnlen(s, m), k);
                    for (at = 0; at < n && s[at] != x; at++);
                    for (last = n; last >= 0 && s[last] != x; last--);
                    IS("strchrnul", strchrnul(s, x), s + at);
                    IS("strchr", strchr(s, x), at < n || !x ? s + at : 0);
                    IS("strrchr", strrchr(s, x), last >= 0 ? s + last : 0);
                    IS("memchr", memchr(s, x, k), at < k ? s + at : 0);
                    for (last = (int)k - 1; last >= 0 && s[last] != x; last--);
                    IS("memrchr", memrchr(s, x, k), last >= 0 ? s + last : 0);
                    for (at = 0; s[at] == t[at] && s[at]; at++);
                    int apart = sign((unsigned char)s[at] - (unsigned char)t[at]);
                    IS("strcmp", sign(strcmp(s, t)), apart);
                    IS("strncmp", sign(strncmp(s, t, m)), at < m ? apart : 0);
                    FILL(); for (int i = 0; i <= n; i++) d[from + i] = s[i];
                    IS("stpcpy", stpcpy(c + from, s), c + from + n); SAME("stpcpy");
                    FILL(); for (int i = 0; i <= n; i++) d[to + i] = s[i];
                    IS("strcpy", strcpy(c + to, s), c + to); SAME("strcpy");
                    size_t size = some(n + 20);
                    FILL(); for (int i = 0; i < size; i++) d[to + i] = i < n ? s[i] : 0;
                    IS("stpncpy", stpncpy(c + to, s, size), c + to + (size < n ? size : n)); SAME("stpncpy");
                    FILL(); for (int i = 0; i < size; i++) d[to + i] = i < n && i < size - 1 ? s[i] : i <= n ? 0 : '#';
                    IS("strlcpy", strlcpy(c + to, s, size), n); SAME("strlcpy");
                    FILL(); c[to] = d[to] = c[to + 1] = d[to + 1] = '.'; c[to + 2] = 0; for (int i = 0; i <= k; i++) d[to + 2 + i] = i < k ? s[i] : 0;
                    IS("strncat", strncat(c + to, s, m), c + to); SAME("strncat");
                }
                puts("done");
                return 0;
            }
            """, "-fno-builtin"));

    [Fact]
    public void PrintsFloatingPointNumbers() => Assert.Equal(
        "3.141593 -0.500 1.234568e+04 0.0001 1e+100 inf nan 0x1.8p+1\n" +
        "0.1000000000000000055511151231257827 179769313486231570814527423731704356798070567525844996598917476803157260780028538760589558632766878171540458953514382464234321326889464182768467546703537516986049910576551282076245490090389328944075868508455133942304583236903222948165808559332123348274797826204144723168738177180919299881250404026184124858368\n" +
        "4.9406564584124654e-324 2 2 4 1 0.5\n" +
        "0.333333333333333333333333333333333317 1.18973149535723176508575932662800702e+4932 3.36210314311209350626267781732175260e-4932\n" +
        "1.000000 2.50 0x1.921fb54442d18469898cc51701b8p+1\n",
        Run(
            """
            #include <stdio.h>
            #include <math.h>
            #include <float.h>
            int main(void)
            {
                volatile double zero = 0;
                printf("%f %.3f %e %g %g %f %f %a\n", 4 * atan(1.0), -0.5, 12345.678, 0.0001, 1e100, 1 / zero, NAN, 3.0);
                printf("%.34f %.0f\n", 0.1, DBL_MAX);
                printf("%.17g %.0f %.0f %.0f %.0f %g\n", 4.9406564584124654e-324, 1.5, 2.5, 3.5, 0.51, 0.5);
                printf("%.36Lf %.35Le %.35Le\n", 1.0L / 3, LDBL_MAX, LDBL_MIN);
                printf("%f %.2Lf %La\n", 1.0f, 2.5L, 3.14159265358979323846264338327950288L);
                return 0;
            }
            """));

    [Fact]
    public void AllocatesMemoryOfEverySize()
    {
        Assert.Equal("ok\n", Run(
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <malloc.h>
            #define COUNT 500
            static unsigned char *blocks[COUNT];
            static size_t sizes[COUNT];
            static unsigned state = 1;
            static unsigned next(void) { return (state = state * 1103515245u + 12345u) >> 8; }
            static int check(int i)
            {
                for (size_t k = 0; k < sizes[i]; k++) if (blocks[i][k] != (unsigned char)(i * 7 + 1)) return 0;
                return 1;
            }
            int main(void)
            {
                // Small ones, and some that musl maps pages for of their own
                for (int round = 0; round < 20000; round++)
                {
                    int i = next() % COUNT;
                    size_t size = next() % (next() % 64 == 0 ? 400000 : 600);
                    if (blocks[i] && !check(i)) { printf("lost %d\n", i); return 1; }
                    if (blocks[i] && next() % 2)
                    {
                        free(blocks[i]);
                        blocks[i] = NULL;
                        sizes[i] = 0;
                        continue;
                    }
                    size_t kept = sizes[i] < size ? sizes[i] : size;
                    unsigned char *moved = realloc(blocks[i], size);
                    if (!moved || (size_t)moved % 16) { printf("no block of %zu\n", size); return 1; }
                    for (size_t k = 0; k < kept; k++) if (moved[k] != (unsigned char)(i * 7 + 1)) { printf("moved %d\n", i); return 1; }
                    memset(moved, i * 7 + 1, size);
                    blocks[i] = moved;
                    sizes[i] = size;
                }

                size_t large = 64 << 20;
                char *zeros = calloc(large, 1);
                if (!zeros) return 2;
                for (size_t i = 0; i < large; i += 4096) if (zeros[i]) return 3;
                zeros[large - 1] = 1;
                zeros = realloc(zeros, 2 * large);
                if (!zeros || zeros[large - 1] != 1) return 4;
                free(zeros);
                void *aligned = aligned_alloc(4096, 8192);
                if (!aligned || (size_t)aligned % 4096) return 5;
                free(aligned);
                volatile size_t too_much = (size_t)1 << 56;
                void *volatile none = malloc(too_much);
                if (none) return 6;
                puts("ok");
                return 0;
            }
            """));
    }

    /// <summary>The functions of the library, which clang is kept from putting its own in place of.</summary>
    [Fact]
    public void CopiesAndFillsBlocksOfAnySizeAnywhere() => Assert.Equal(
        "39300 blocks, 0 wrong\n",
        Run(
            """
            #include <stdio.h>
            #include <string.h>
            enum { Size = 300 };
            static unsigned char expected[Size], block[Size];
            static int blocks, wrong;
            static void start(void) { for (int i = 0; i < Size; i++) expected[i] = block[i] = i * 7 + 1; }
            static void check(void *result, void *to) { blocks++; wrong += result != to || memcmp(expected, block, Size) != 0; }
            int main(void)
            {
                for (int from = 0; from < 10; from++)
                    for (int to = 0; to < 10; to++)
                        for (int size = 0; size <= 130; size++)
                        {
                            /* (one after the other, and over each other from either side) */
                            start();
                            for (int i = 0; i < size; i++) expected[140 + to + i] = block[from + i];
                            check(memcpy(block + 140 + to, block + from, size), block + 140 + to);
                            start();
                            unsigned char kept[130];
                            for (int i = 0; i < size; i++) kept[i] = block[from * 5 + i];
                            for (int i = 0; i < size; i++) expected[to * 5 + i] = kept[i];
                            check(memmove(block + to * 5, block + from * 5, size), block + to * 5);
                            start();
                            for (int i = 0; i < size; i++) expected[to + i] = (unsigned char)(from * 99);
                            check(memset(block + to, from * 99 + 256, size), block + to);
                        }
                printf("%d blocks, %d wrong\n", blocks, wrong);
                return 0;
            }
            """,
            "-fno-builtin"));

    [Fact]
    public void ComparesBlocksOfAnySizeAnywhere() => Assert.Equal(
        "ok -1 1 0\n",
        Run(
            """
            #include <stdio.h>
            #include <string.h>
            #include <strings.h>
            #include <stdlib.h>
            static int sign(int x) { return (x > 0) - (x < 0); }
            static int least(const void *a, const void *b, size_t n)
            {
                const volatile unsigned char *p = a, *q = b;
                for (; n; n--, p++, q++) if (*p != *q) return *p < *q ? -1 : 1;
                return 0;
            }
            static int by_name(const void *a, const void *b) { return memcmp(a, b, 5); }
            int main(int argc, char **argv)
            {
                static unsigned char a[400], b[400];
                for (int n = 0; n < 150; n++)
                    for (int at = 0; at <= n; at++) {
                        int from = n % 9, to = at % 7;
                        for (int i = 0; i < 200; i++) a[from + i] = b[to + i] = (unsigned char)(i * 29 + n);
                        b[to + at] ^= 0x80 | at;
                        if (sign(memcmp(a + from, b + to, n)) != least(a + from, b + to, n)) return 1;
                        if (!bcmp(a + from, b + to, n) != !least(a + from, b + to, n)) return 2;
                    }
                char names[4][5] = { "peas", "beans", "bean", "leek" };
                qsort(names, 4, 5, by_name);
                if (memcmp(names, "bean\0beansleek\0peas", 20)) return 3;
                /* what is compared is read before it is written to */
                int same = memcmp(a, b, argc);
                a[0] = 1, b[0] = 2;
                int before = memcmp(a, b, argc);
                a[0] = 3;
                printf("ok %d %d %d\n", sign(before), sign(memcmp(a, b, argc)), same - same);
                return 0;
            }
            """));

    [Fact]
    public void UsesFilesAndDirectories()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <dirent.h>
            #include <errno.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>
            static int by_name(const struct dirent **a, const struct dirent **b) { return strcmp((*a)->d_name, (*b)->d_name); }
            int main(void)
            {
                char line[100], cwd[100];
                if (!getcwd(cwd, sizeof cwd) || strcmp(cwd, "/")) return 1;
                if (mkdir("/data", 0755) || mkdir("/data", 0755) != -1 || errno != EEXIST) return 2;
                FILE *f = fopen("/data/numbers.txt", "w");
                if (!f) return 3;
                for (int i = 0; i < 2000; i++) fprintf(f, "line %d\n", i);
                if (fclose(f)) return 4;

                f = fopen("data/numbers.txt", "r+");
                long sum = 0;
                int n, count = 0;
                while (fgets(line, sizeof line, f)) { if (sscanf(line, "line %d", &n) != 1) return 5; sum += n; count++; }
                if (!feof(f) || ferror(f)) return 6;
                printf("%d lines, sum %ld, at %ld\n", count, sum, ftell(f));
                fseek(f, 5, SEEK_SET);
                fputs("X", f);
                rewind(f);
                printf("%s", fgets(line, sizeof line, f));
                fclose(f);

                f = fopen("data/numbers.txt", "a");
                fputs("the end\n", f);
                fclose(f);
                struct stat s;
                if (stat("data/numbers.txt", &s) || !S_ISREG(s.st_mode)) return 7;
                printf("size %lld\n", (long long)s.st_size);

                if (chdir("data") || rename("numbers.txt", "renamed.txt") || access("numbers.txt", F_OK) != -1 || errno != ENOENT) return 9;
                if (fopen("none", "r") || strcmp(strerror(errno), "No such file or directory")) return 10;
                struct dirent **names;
                n = scandir(".", &names, NULL, by_name);
                for (int i = 0; i < n; i++) printf("%s%s ", names[i]->d_name, names[i]->d_type == DT_DIR ? "/" : "");
                puts("");
                f = tmpfile();
                if (f) return 11;
                if (mkdir("/tmp", 0777) || !(f = tmpfile())) return 12;
                fputs("temporary", f);
                rewind(f);
                puts(fgets(line, sizeof line, f));
                fclose(f);
                if (rmdir("/data") != -1 || errno != ENOTEMPTY || remove("renamed.txt") || remove("/data") || rmdir("/tmp")) return 13;
                return 0;
            }
            """, model);
        program.Host.RootDirectory = _directory;

        int code = program.Run();
        Assert.Equal("2000 lines, sum 1999000, at 18890\nline X\nsize 18898\n./ ../ renamed.txt \ntemporary\n", program.Output);
        Assert.Equal(0, code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public void LocksARangeOfAFile()
    {
        // (what a database does before it reads or writes its file; a lock on what is no file is refused)
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <unistd.h>
            int main(void)
            {
                int fd = open("/locked", O_RDWR | O_CREAT, 0644);
                if (fd < 0) return 1;
                struct flock lock = { .l_type = F_WRLCK, .l_whence = SEEK_SET, .l_start = 100, .l_len = 10 };
                if (fcntl(fd, F_SETLK, &lock) || fcntl(fd, F_SETLKW, &lock)) return 2;
                if (fcntl(fd, F_GETLK, &lock) || lock.l_type != F_UNLCK) return 3;
                lock.l_type = F_UNLCK;
                if (fcntl(fd, F_SETLK, &lock)) return 4;
                if (fcntl(1, F_SETLK, &lock) != -1 || errno != EINVAL) return 5;
                return close(fd) || unlink("/locked");
            }
            """, model);
        program.Host.RootDirectory = _directory;

        Assert.Equal(0, program.Run());
        Assert.Empty(program.Logged);
    }

    [Fact]
    public void ReadsArgumentsThatWereNotPassed()
    {
        // (musl's fcntl reads a third argument before it looks at the command, and syscall six after the number)
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <fcntl.h>
            #include <sys/syscall.h>
            #include <unistd.h>
            int main(void)
            {
                int fd = open("/read", O_RDWR | O_CREAT, 0644);
                if (fd < 0) return 1;
                if ((fcntl(fd, F_GETFL) & O_ACCMODE) != O_RDWR) return 2;
                if (syscall(SYS_getpid) != getpid()) return 3;
                return close(fd) || unlink("/read");
            }
            """, model, "-D_GNU_SOURCE");
        program.Host.RootDirectory = _directory;

        Assert.Equal(0, program.Run());
        Assert.Empty(program.Logged);
    }

    [Fact]
    public void HasArgumentsAndAnEnvironment()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <errno.h>
            extern char **environ;
            int main(int argc, char **argv, char **envp)
            {
                for (int i = 0; i < argc; i++) printf("%s|", argv[i]);
                printf("%s|%s|%d", getenv("NAME"), getenv("NONE") ? "there" : "not there", envp == environ && !argv[argc]);
                setenv("NONE", "now", 1);
                fprintf(stderr, "%s %s", getenv("NONE"), program_invocation_short_name);
                return argc;
            }
            """, model, "-D_GNU_SOURCE");
        program.Host.Arguments.AddRange(["one", "", "drei ä"]);
        program.Host.EnvironmentVariables["NAME"] = "a value";

        Assert.Equal(4, program.Run());
        Assert.Equal("program|one||drei ä|a value|not there|1", program.Output);
        Assert.Equal("now program", program.Error);
    }

    [Theory]
    [InlineData("int main(void) { return 3; }", 3, "")]
    [InlineData("int main() { printf(\"not yet flushed\"); exit(4); }", 4, "not yet flushed")]
    [InlineData("int main() { printf(\"lost\"); _Exit(5); }", 5, "")]
    [InlineData("int main() { exit(-1); }", 255, "")]
    [InlineData("static void a(void) { printf(\"a\"); } static void b(void) { printf(\"b\"); } int main() { atexit(a); atexit(b); atexit(a); printf(\"m\"); return 0; }", 0, "maba")]
    [InlineData("__attribute__((constructor)) static void before(void) { printf(\"before \"); } int main() { printf(\"main\"); return 0; }", 0, "before main")]
    [InlineData("int main() { puts(\"dies\"); fflush(stdout); abort(); }", 134, "dies\n")]
    [InlineData("#include <assert.h>\n#line 4 \"program.c\"\nint main(int argc, char **argv) { assert(argc == 9); return 0; }", 134, "")]
    public void EndsWithACode(string source, int code, string output)
    {
        using var program = LinuxProgram.BuildWithLibc("#include <stdio.h>\n#include <stdlib.h>\n" + source, model);

        Assert.Equal(code, program.Run());
        Assert.Equal(output, program.Output);
        Assert.Equal(source.Contains("assert(") ? "Assertion failed: argc == 9 (program.c: main: 4)\n" : "", program.Error);
    }

    [Fact]
    public void SortsParsesAndFormats() => Assert.Equal(
        "1 2 3 5 8 13 21 found 13\n" +
        "6 12 -7 word 2.5 0.001|c\n" +
        "0.1 1.7976931348623157e+308 inf 0 4.94066e-324 tail\n" +
        "0x1.999999999999999999999999999ap-4\n" +
        "255 -8 9223372036854775807 34 42 rest\n" +
        "12 [0123456789] : a b c\n" +
        "2001-09-09 01:46:40 Sunday 252\n" +
        "4 à|日 3 wide\n",
        Run(
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <errno.h>
            #include <locale.h>
            #include <time.h>
            #include <wchar.h>
            static int compare(const void *a, const void *b) { int x = *(const int *)a, y = *(const int *)b; return (x > y) - (x < y); }
            int main(void)
            {
                int numbers[] = { 13, 2, 21, 1, 8, 3, 5 }, key = 13;
                qsort(numbers, 7, sizeof *numbers, compare);
                for (int i = 0; i < 7; i++) printf("%d ", numbers[i]);
                int *found = bsearch(&key, numbers, 7, sizeof *numbers, compare);
                printf("found %d\n", found ? *found : -1);

                int a, b; char word[10], c; double d; float e;
                int n = sscanf(" 12 -7 word 2.5 1e-3c", "%d %i %9s %lf %f%c", &a, &b, word, &d, &e, &c);
                printf("%d %d %d %s %g %g|%c\n", n, a, b, word, d, e, c);

                char *end;
                printf("%g %.17g %g %g ", strtod("0.1", NULL), strtod("1.7976931348623157e308", NULL), strtod("1e999", NULL), strtod("1e-999", NULL));
                printf("%g %s\n", strtod("4.9406564584124654e-324 tail", &end), end + 1);
                printf("%La\n", strtold("0.1", NULL));
                errno = 0;
                printf("%ld %ld %ld ", strtol("ff", NULL, 16), strtol("-10", NULL, 0) + 2, strtol("99999999999999999999", NULL, 10));
                printf("%d %lu%s\n", errno, strtoul("52 rest", &end, 8), end);

                char text[11];
                n = snprintf(text, sizeof text, "%012lld", 12345678901LL);
                char list[] = "a,b,,c", *token = strtok(list, ",");
                printf("%d [%s] :", n, text);
                for (; token; token = strtok(NULL, ",")) printf(" %s", token);
                puts("");

                time_t when = 1000000000;
                struct tm *t = gmtime(&when);
                strftime(word, sizeof word, "%j", t);
                char date[64];
                strftime(date, sizeof date, "%Y-%m-%d %H:%M:%S %A ", t);
                printf("%s%s\n", date, word);

                setlocale(LC_ALL, "C.UTF-8");
                wchar_t wide[8];
                printf("%zu %lc|%ls %zu wide\n", mbstowcs(wide, "à日xy", 8), wide[0], (wchar_t[]){ wide[1], 0 }, strlen("日"));
                return 0;
            }
            """));

    [Fact]
    public void ComputesWithTheLibrarysMathematics() => Assert.Equal(
        "0.8414709848078965 0.54030230586813977 1.5574077246549023 1.4142135623730951\n" +
        "2.7182818284590451 0.69314718055994529 1024 0.33333333333333331 1.5707963267948966\n" +
        "3 -4 -3 4 2 -2 2.5 1 5 0.75 3\n" +
        "0.88622692545275827 0.52049987781304652 1.1447298858494002 0.76519768655796661\n" +
        "0.84147096 7.3890562 3.1622777\n" +
        "0.8414709848078965066525023216302991 1.4142135623730950488016887242096980 2.7182818284590450907955982984276488\n" +
        "-5+10i 0.44+0.08i -1+0i 5\n" +
        "1 0 1 1\n",
        Run(
            """
            #include <stdio.h>
            #include <math.h>
            #include <complex.h>
            int main(void)
            {
                volatile double one = 1, two = 2, half = 0.5, pi = 3.14159265358979323846;
                volatile float f = 1, g = 2, h = 10;
                volatile long double l = 1, m = 2;
                int exponent;
                double whole;
                printf("%.17g %.17g %.17g %.17g\n", sin(one), cos(one), tan(one), sqrt(two));
                printf("%.17g %.17g %.17g %.17g %.17g\n", exp(one), log(two), pow(two, 10), pow(two + 1, -one), asin(one));
                printf("%g %g %g %g %g %g ", ceil(two + half), floor(-3 - half), round(-two - half), round(3 + half), rint(two + half), trunc(-two - half));
                printf("%g %g %g ", fmod(one * 7.5, 5), remainder(one * 7, two + 1), hypot(two + 1, 4));
                printf("%g ", frexp(one * 6, &exponent));
                printf("%d\n", exponent);
                printf("%.17g %.17g %.17g %.17g\n", tgamma(one * 1.5), erf(half), lgamma(one * 0 + 0.5) * 2, j0(one));
                printf("%.8g %.8g %.8g\n", sinf(f), expf(g), sqrtf(h));
                printf("%.34Lf %.34Lf %.34Lf\n", sinl(l), sqrtl(m), expl(l));
                volatile double complex z = 1 + 2 * I, w = 3 + 4 * I;
                double complex product = z * w, quotient = z / w, square = cpow(I * one, 2);
                printf("%g%+gi %g%+gi %.0f%+.0fi %g\n", creal(product), cimag(product), creal(quotient), cimag(quotient), creal(square), fabs(cimag(square)), cabs(w));
                printf("%d %d %d %d\n", !!isnan(sqrt(-one)), !!signbit(one), !!isinf(one / (one - 1)), modf(two + half, &whole) == half && whole == 2);
                return 0;
            }
            """));

    /// <summary>
    /// What clang makes vectors of in the library itself, some of more than 512 bits: the rounds of SHA-512 behind
    /// <c>crypt</c>, and products of complex numbers that have an infinity in them. (The library may be built without
    /// them, and is the same then.)
    /// </summary>
    [Fact]
    public void TheLibraryComputesWithVectors() => Assert.Equal(
        "$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1\n" +
        "$5$saltstring$5B8vYYiY.CVt1RlTTf8KbXBH3hsxY/GNooZaBBGWEc5\n" +
        "$1$abcdefgh$ZTWdrWKsDtEgwgYjCqrM50\n" +
        "inf inf | -inf inf | 1.0 7.0\n" +
        "123456789 JowK5\n",
        Run(
            """
            #define _GNU_SOURCE
            #include <stdio.h>
            #include <stdlib.h>
            #include <math.h>
            #include <complex.h>
            #include <crypt.h>
            int main(void)
            {
                volatile double complex a = CMPLX(INFINITY, NAN), b = CMPLX(1, 1), c = CMPLX(3, 1), d = CMPLX(1, 2);
                volatile float complex e = CMPLXF(-INFINITY, 1), f = CMPLXF(1, -0.5f);
                puts(crypt("Hello world!", "$6$saltstring"));
                puts(crypt("Hello world!", "$5$saltstring"));
                puts(crypt("0.s0.l33t", "$1$abcdefgh$"));
                double complex p = a * b, r = c * d;
                float complex q = e * f;
                printf("%.0f %.0f | %.0f %.0f | %.1f %.1f\n", fabs(creal(p)), fabs(cimag(p)), crealf(q), cimagf(q), creal(r), cimag(r));
                printf("%ld %s\n", a64l(l64a(123456789)), l64a(123456789));
                return 0;
            }
            """));

    [Fact]
    public void PassesStructuresAndVariableArgumentsWithTheLibrary() => Assert.Equal(
        "div 6 2, 6000000000 1\n[7 eight 9.5 10 11 12 13 14 15 16.25]\nsum 15 of 5, 1+2 3.5 abc 4 5\n",
        Run(
            """
            #include <stdarg.h>
            #include <stdio.h>
            #include <stdlib.h>
            struct small { int a, b; };
            struct mixed { double d; char name[4]; };
            struct large { long values[5]; };
            static char *format(const char *text, ...)
            {
                va_list list, again;
                va_start(list, text);
                va_copy(again, list);
                int size = vsnprintf(NULL, 0, text, list);
                va_end(list);
                char *made = malloc(size + 1);
                vsnprintf(made, size + 1, text, again);
                va_end(again);
                return made;
            }
            __attribute__((noinline)) static struct large make(long from)
            {
                struct large l;
                for (int i = 0; i < 5; i++) l.values[i] = from + i;
                return l;
            }
            __attribute__((noinline)) static void show(int count, ...)
            {
                va_list list;
                va_start(list, count);
                struct large l = va_arg(list, struct large);
                struct small s = va_arg(list, struct small);
                struct mixed m = va_arg(list, struct mixed);
                long last = va_arg(list, long), very_last = va_arg(list, int);
                va_end(list);
                long sum = 0;
                for (int i = 0; i < count; i++) sum += l.values[i];
                printf("sum %ld of %d, %d+%d %g %s %ld %ld\n", sum, count, s.a, s.b, m.d, m.name, last, very_last);
            }
            int main(void)
            {
                div_t d = div(20, 3);
                lldiv_t l = lldiv(12000000001LL, 2);
                printf("div %d %d, %lld %lld\n", d.quot, d.rem, l.quot, l.rem);
                char *text = format("[%d %s %g %d %d %d %d %d %d %Lg]", 7, "eight", 9.5, 10, 11, 12, 13, 14, 15, 16.25L);
                puts(text);
                free(text);
                show(5, make(1), (struct small){ 1, 2 }, (struct mixed){ 3.5, "abc" }, 4L, 5);
                return 0;
            }
            """));

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 1, 2, 3, 500, TimeSpan.Zero);
    }

    [Fact]
    public void ReadsTheClockItsHostGivesAndSleeps()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <stdio.h>
            #include <time.h>
            #include <unistd.h>
            int main(void)
            {
                struct timespec t;
                clock_gettime(CLOCK_REALTIME, &t);
                printf("%s%ld", asctime(gmtime(&t.tv_sec)), t.tv_nsec);
                nanosleep(&(struct timespec){ 0, 1000000 }, NULL);
                return sleep(2);
            }
            """, model);
        var slept = new List<TimeSpan>();
        program.Host.TimeProvider = new Clock();
        program.Host.Sleep = slept.Add;

        Assert.Equal(0, program.Run());
        Assert.Equal("Wed Dec 23 01:02:03 2026\n500000000", program.Output);
        Assert.Equal([TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2)], slept);
    }

    [Fact]
    public void KnowsWhereItsStackIs()
    {
        // (what a program asks that ends a recursion itself, or that looks for pointers in its stack)
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <pthread.h>
            #include <stdio.h>
            static char *low, *high;
            static int is_inside(int depth)
            {
                volatile char here[1000];
                here[depth] = 1;
                return (char *)here >= low && (char *)here + sizeof here <= high && (depth == 0 || is_inside(depth - 1)) && here[depth];
            }
            int main(int argc, char **argv)
            {
                pthread_attr_t attributes;
                size_t size;
                int state;
                if (pthread_getattr_np(pthread_self(), &attributes) || pthread_attr_getstack(&attributes, (void **)&low, &size)) return 1;
                high = low + size;
                printf("%zu\n", size);
                return !is_inside(100) || pthread_attr_getdetachstate(&attributes, &state) || state != PTHREAD_CREATE_JOINABLE || pthread_attr_destroy(&attributes);
            }
            """, model, "-D_GNU_SOURCE");

        Assert.Equal(0, program.Run());
        long size = long.Parse(program.Output, CultureInfo.InvariantCulture);
        if (model == AddressModel.Isolated)
        {
            Assert.Equal(program.Program.Linked.ScriptSymbols["__stack_high"] - program.Program.Linked.ScriptSymbols["__stack_low"], size);
        }
        else
        {
            Assert.InRange(size, 200_000, 1L << 40);
        }
    }

    [Fact]
    public void ReadsItsStandardInput()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <stdio.h>
            int main(void)
            {
                char *line = NULL;
                size_t room = 0;
                long total = 0;
                int n;
                if (getline(&line, &room, stdin) != 6) return 1;
                printf("%s", line);
                while (scanf("%d", &n) == 1) total += n;
                printf("%ld\n", total);
                return 0;
            }
            """, model, "-D_GNU_SOURCE");
        program.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes("first\n1 2 3\n4\n"));

        Assert.Equal(0, program.Run());
        Assert.Equal("first\n10\n", program.Output);
    }
}

/// <summary>Programs with a memory of their own.</summary>
public sealed class IsolatedLibcTests() : LibcTests(AddressModel.Isolated);

/// <summary>Programs whose pointers are addresses of the host.</summary>
public sealed class HostAddressLibcTests() : LibcTests(AddressModel.Host);
