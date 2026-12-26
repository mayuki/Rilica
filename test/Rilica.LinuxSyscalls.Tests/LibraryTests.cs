using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// C libraries without <c>main</c>, linked with musl: started once, and their functions called by the host as often as
/// it likes. They need the sysroot that <c>eng/musl/build.sh</c> builds, and are skipped without it.
/// </summary>
public abstract class LibraryTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-library-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly string[] s_exports = ["constructed", "make", "drop", "describe", "parse", "error", "append", "read_back", "argument"];

    private const string Source =
        """
        #include <errno.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>

        static int constructions;
        static char *table;
        __attribute__((constructor)) static void construct(void)
        {
            constructions++;
            table = malloc(100);
            strcpy(table, getenv("NAME") ? getenv("NAME") : "no name");
        }

        int constructed(void) { return constructions; }
        const char *argument(void) { return program_invocation_name; }

        struct item { int number; char name[60]; };
        struct item *make(int number)
        {
            struct item *item = malloc(sizeof *item);
            if (!item) return NULL;
            item->number = number;
            snprintf(item->name, sizeof item->name, "%s-%d", table, number);
            return item;
        }
        void drop(struct item *item) { free(item); }
        int describe(const struct item *item, char *buffer, long size) { return snprintf(buffer, size, "%d:%s:%.2f", item->number, item->name, item->number / 4.0); }

        long parse(const char *text) { errno = 0; return strtol(text, NULL, 10); }
        int error(void) { return errno; }

        int append(int number)
        {
            FILE *file = fopen("/log.txt", "a");
            if (!file) return -errno;
            fprintf(file, "%d\n", number);
            return fclose(file);
        }
        int read_back(void)
        {
            FILE *file = fopen("/log.txt", "r");
            if (!file) return -errno;
            int sum = 0, number;
            while (fscanf(file, "%d", &number) == 1) sum += number;
            fclose(file);
            return sum;
        }
        """;

    private LinuxProgram Build() => LinuxProgram.BuildLibrary("#define _GNU_SOURCE\n" + Source, model, s_exports);

    [Fact]
    public void IsStartedOnceAndCalledManyTimes()
    {
        using var library = Build();
        library.Host.RootDirectory = _directory;
        library.Host.EnvironmentVariables["NAME"] = "item";
        library.Initialize();
        Assert.Equal(1, library.Call<int>("constructed"));
        Assert.Equal("program", library.StringAt(library.CallForPointer("argument")));

        // A buffer of the caller's: here pages of the program's own, which the library gave
        long buffer = library.CallForPointer("make", 0);
        for (int i = 1; i <= 2000; i++)
        {
            long item = library.CallForPointer("make", i);
            Assert.NotEqual(0, item);
            string expected = FormattableString.Invariant($"{i}:item-{i}:{i / 4.0:F2}");
            Assert.Equal(expected.Length, library.Call<int>("describe", library.Pointer(item), library.Pointer(buffer), 60L));
            Assert.Equal(expected, library.StringAt(buffer));
            library.Call<object?>("drop", library.Pointer(item));
        }

        // errno, which lies in the thread's own structure
        library.WriteString(buffer, "99999999999999999999");
        Assert.Equal(long.MaxValue, library.Call<long>("parse", library.Pointer(buffer)));
        Assert.Equal(34, library.Call<int>("error"));
        library.WriteString(buffer, "-12");
        Assert.Equal(-12, library.Call<long>("parse", library.Pointer(buffer)));
        Assert.Equal(0, library.Call<int>("error"));

        for (int i = 1; i <= 100; i++)
        {
            Assert.Equal(0, library.Call<int>("append", i));
        }

        Assert.Equal(5050, library.Call<int>("read_back"));
        Assert.Equal(100, File.ReadAllLines(Path.Combine(_directory, "log.txt")).Length);

        // Another start does nothing
        library.Initialize();
        Assert.Equal(1, library.Call<int>("constructed"));
        Assert.Empty(library.Logged);
        Assert.Equal("", library.Error);
    }

    [Fact]
    public void NeedsNoDirectoryAndNoArguments()
    {
        using var library = Build();
        library.Host.Arguments.Clear();
        library.Initialize();

        long item = library.CallForPointer("make", 7), buffer = library.CallForPointer("make", 0);
        Assert.Equal("7:no name-7:1.75".Length, library.Call<int>("describe", library.Pointer(item), library.Pointer(buffer), 60L));
        Assert.Equal("7:no name-7:1.75", library.StringAt(buffer));
        Assert.Equal("", library.StringAt(library.CallForPointer("argument")));
        Assert.Equal(-(int)LinuxErrno.NoEntry, library.Call<int>("append", 1));
        Assert.Empty(library.Logged);
    }

    [Fact]
    public void KeepsWhatItPrintsUntilItIsFlushedOrEnded()
    {
        using var library = LinuxProgram.BuildLibrary(
            """
            #include <stdio.h>
            #include <stdlib.h>
            static void at_end(void) { printf("end"); }
            __attribute__((constructor)) static void construct(void) { atexit(at_end); }
            void print(int number) { printf("%d ", number); }
            int flush(void) { return fflush(NULL); }
            """, model, "print", "flush", "exit");
        library.Initialize();
        library.Call<object?>("print", 1);
        library.Call<object?>("print", 2);
        Assert.Equal("", library.Output);

        Assert.Equal(0, library.Call<int>("flush"));
        Assert.Equal("1 2 ", library.Output);

        // The end of a library is its C library's exit, if the caller wants one
        library.Call<object?>("print", 3);
        Assert.Equal(5, library.Host.Run(_ => library.Program.Call("exit", 5)));
        Assert.Equal("1 2 3 end", library.Output);
    }

    [Theory]
    [InlineData("set_error", "int set_error(void) { errno = 5; return errno; }")]
    [InlineData("print", "int print(void) { return puts(\"text\"); }")]
    [InlineData("open_file", "int open_file(void) { return !fopen(\"/x\", \"r\"); }")]
    public void SaysThatItWasNotStarted(string name, string source) => AssertIsNotStarted(name, source);

    private protected void AssertIsNotStarted(string name, string source)
    {
        using var library = LinuxProgram.BuildLibrary("#include <errno.h>\n#include <stdio.h>\n#include <stdlib.h>\n" + source, model, name);

        var error = Assert.Throws<InvalidOperationException>(() => library.Call<object>(name));
        Assert.Contains("--start", error.Message);
        Assert.Contains("LinuxSyscallHost.Initialize", error.Message);
    }

    [Fact]
    public void AFunctionThatNeedsNothingOfTheLibraryWorksBeforeTheStart()
    {
        using var library = LinuxProgram.BuildLibrary("#include <string.h>\nstatic const char *volatile text = \"a needle\"; long size(void) { return strlen(strstr(text, \"need\")); }", model, "size");

        Assert.Equal(6, library.Call<long>("size"));
    }
}

/// <summary>Libraries with a memory of their own.</summary>
public sealed class IsolatedLibraryTests() : LibraryTests(AddressModel.Isolated)
{
    [Theory]
    [InlineData("allocate", "void *allocate(void) { return malloc(100); }")]
    [InlineData("allocate_much", "void *allocate_much(void) { return malloc(1000000); }")]
    public void ItsMallocNeedsTheStart(string name, string source) => AssertIsNotStarted(name, source);
}

/// <summary>Libraries whose pointers are addresses of the host.</summary>
public sealed class HostAddressLibraryTests() : LibraryTests(AddressModel.Host)
{
    [Fact]
    public void ItsMallocIsTheHostsAndNeedsNoStart()
    {
        using var library = LinuxProgram.BuildLibrary(
            "#include <stdlib.h>\nint allocate(void) { char *volatile p = malloc(1000000); if (!p) return 0; p[999999] = 7; int last = p[999999]; free(p); return last; }",
            AddressModel.Host, "allocate");

        Assert.Equal(7, library.Call<int>("allocate"));
    }
}
