using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What the paths of Windows are to a library that has all files of its process (<see cref="LinuxSyscallHost.FileSystemRoot"/>).</summary>
[Collection(typeof(DefaultHostCollection))]
public sealed class WindowsPathTests : IDisposable
{
    private const string Source =
        """
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <unistd.h>

        int load(const char *path, char *to)
        {
            FILE *file = fopen(path, "r");
            if (!file) return -errno;
            fgets(to, 100, file);
            return fclose(file);
        }
        int save(const char *path, char *to)
        {
            FILE *file = fopen(path, "w");
            return file ? fclose(file) : -errno;
        }
        int change(const char *path, char *to) { return chdir(path) || !getcwd(to, 1000) ? -errno : 0; }
        int resolve(const char *path, char *to) { char *found = realpath(path, NULL); return found ? strcpy(to, found), 0 : -errno; }
        static int from = AT_FDCWD;
        int start(const char *path, char *to) { return from = open(path, O_RDONLY | O_DIRECTORY), from < 0 ? -errno : 0; }
        int follow(const char *path, char *to) { return readlinkat(from, path, to, 1000) < 0 ? -errno : 0; }
        int lead(const char *path, char *to)
        {
            struct stat s;
            if (fstatat(from, path, &s, AT_SYMLINK_NOFOLLOW)) return -errno;
            long length = readlinkat(from, path, to, 1000);
            return length < 0 ? -errno : length == s.st_size ? 0 : 1;
        }
        int kind(const char *path, char *to) { struct stat s; return stat(path, &s) ? -errno : S_ISDIR(s.st_mode) ? 1 : S_ISREG(s.st_mode) ? 2 : 3; }
        int list(const char *path, char *to)
        {
            DIR *directory = opendir(path);
            if (!directory) return -errno;
            for (struct dirent *entry; (entry = readdir(directory));) strcat(strcat(to, entry->d_name), " ");
            return closedir(directory);
        }
        int temporary(const char *path, char *to)
        {
            FILE *file = tmpfile();
            return file && fputs("text", file) >= 0 && !fseek(file, 0, SEEK_SET) && fgets(to, 100, file) ? fclose(file) : -errno;
        }
        int replace(const char *path, char *to)
        {
            char other[1000];
            int file = open(path, O_RDWR), result = -1;
            FILE *anew = fopen(strcat(strcpy(other, path), ".new"), "w");
            if (file >= 0 && anew && fputs("anew", anew) >= 0 && !fclose(anew) && !rename(other, path)) result = read(file, to, 100);
            close(file);
            return result < 0 ? -errno : result;
        }
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-paths-").FullName;
    private readonly CompiledProgram _library;

    public WindowsPathTests()
    {
        LinuxSyscallHost.Default = null;
        _library = LinuxProgram.BuildSelfStarting(Source, "load", "save", "change", "resolve", "start", "follow", "lead", "kind", "list", "temporary", "replace");
        File.WriteAllText(Path.Combine(_directory, "file.txt"), "content");
    }

    public void Dispose()
    {
        LinuxSyscallHost.Default = null;
        _library.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>The directory as the library has it: <c>/C:/Users</c>.</summary>
    private string OfTheLibrary => "/" + _directory.Replace('\\', '/');

    private static void SkipUnlessWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has drives.");

    private unsafe (int Result, string Text) Call(string name, string path)
    {
        byte* text = stackalloc byte[1001];
        new Span<byte>(text, 1001).Clear();
        fixed (byte* start = Encoding.UTF8.GetBytes(path + "\0"))
        {
            int result = _library.Call<int>(name, (nint)start, (nint)text);
            return (result, Marshal.PtrToStringUTF8((nint)text)!);
        }
    }

    [Fact]
    public void AFileIsFoundByEveryWayToWriteItsPath()
    {
        SkipUnlessWindows();
        string slashes = _directory.Replace('\\', '/');
        string[] paths =
        [
            $@"{_directory}\file.txt", $"{slashes}/file.txt", $"/{slashes}/file.txt", $"//{slashes}/file.txt", $@"\\?\{_directory}\file.txt",
            $"{char.ToLowerInvariant(slashes[0])}{slashes[1..]}/./x/../file.txt",

            // (as .NET joins them)
            Path.Combine(slashes, "file.txt"),
        ];
        Assert.All(paths, path => Assert.Equal((0, "content"), Call("load", path)));

        // (as a library writes it that takes a path without a slash at its beginning for one from its directory)
        Assert.Equal((0, "/C:/Windows"), Call("change", "/C:/Windows"));
        Assert.Equal((0, "content"), Call("load", $@"/C:/Windows/{_directory}\file.txt"));

        Assert.Equal((0, OfTheLibrary), Call("change", _directory));
        Assert.Equal((0, "content"), Call("load", "file.txt"));
        Assert.Equal((0, "content"), Call("load", @"..\" + Path.GetFileName(_directory) + @"\file.txt"));
        Assert.Equal((0, $"{OfTheLibrary}/file.txt"), Call("resolve", "file.txt"));
        Assert.Equal((0, $"{OfTheLibrary}/file.txt"), Call("resolve", $@"{_directory}\file.txt"));
    }

    /// <summary>What a path leads to for a program that is in <c>/C:/www</c>, as Linux has it.</summary>
    [Theory]
    [InlineData("html/a/b.txt", "C:|www|html|a|b.txt")]
    [InlineData("/C:/www/html/b.txt", "C:|www|html|b.txt")]
    [InlineData("//c:/x", "C:|x")]
    [InlineData("../../D:/x", "D:|x")]
    [InlineData("/UNC", "UNC")]
    [InlineData("/UNC/server/share/x", "UNC|server|share|x")]
    [InlineData("/UNC/SERVER/share", "UNC|SERVER|share")]
    [InlineData("/unc/server/share", null)]
    [InlineData("/etc/passwd", null)]
    [InlineData("/dev/null", "dev|null")]
    [InlineData("/dev", "dev")]
    [InlineData("/dev/tty", "dev|tty")]
    [InlineData("/dev/tty1", null)]
    [InlineData("/dev/stdout", "dev|stdout")]
    [InlineData("/dev/fd/1", "dev|fd|1")]
    [InlineData("/dev/fd/3", null)]
    [InlineData("/dev/fd/01", null)]
    [InlineData("/dev/fd/-1", null)]
    [InlineData("/dev/fd", null)]
    [InlineData("/dev/stdout/x", null)]
    [InlineData("/dev/zero", "dev|zero")]
    [InlineData("/dev/full", "dev|full")]
    [InlineData("/dev/random", "dev|random")]
    [InlineData("/dev/urandom", "dev|urandom")]
    [InlineData("/dev/urandom/x", null)]
    [InlineData("/dev/kmsg", null)]

    // (one that the user has not named is not asked)
    [InlineData("/UNC/other/share/x", null)]
    [InlineData("/UNC/?/GLOBALROOT/x", null)]
    [InlineData("/UNC/./pipe/x", null)]
    public void APathOfLinuxLeadsToADriveOrAShare(string path, string? parts) => LeadsTo(parts, path, [@"\\server\share\dir"]);

    /// <summary>
    /// What nobody is known to have written is read as on Linux, where these are names, and no file has such a name: what a
    /// server is asked for, or a file of an archive, does not leave the directory that it is looked for in.
    /// </summary>
    [Theory]
    [InlineData(@"C:\x")]
    [InlineData("C:/x")]
    [InlineData("C:")]
    [InlineData("c:x")]
    [InlineData(@"..\..\x")]
    [InlineData(@"..\")]
    [InlineData(@".\x")]
    [InlineData(@"\x")]
    [InlineData(@"sub\x")]
    [InlineData(@"sub\")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"\\?\C:\x")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("x:stream")]
    [InlineData("x?")]
    [InlineData("x\u0001")]
    [InlineData(".. ")]
    [InlineData("...")]
    public void WhatNobodyIsKnownToHaveWrittenLeavesNoDirectory(string asked) =>
        Assert.All((string[])["", "html/", "/C:/www/", "/C:/www/html/", "../", "/UNC/server/share/"], before => LeadsTo(null, before + asked, ["-x", "html", "a=b", @"\\server\share"]));

    /// <summary>A whole path is given to a program as Linux has it, and all else as it is.</summary>
    [Theory]
    [InlineData(@"C:\data\x y.db", "/C:/data/x y.db")]
    [InlineData("c:/data/", "/c:/data/")]
    [InlineData(@"C:\", "/C:/")]
    [InlineData(@"C:\data\..\x", "/C:/data/../x")]
    [InlineData(@"\\server\share\x", "/UNC/server/share/x")]
    [InlineData(@"\\?\C:\x", "/C:/x")]
    [InlineData(@"\\?\UNC\server\share\x", "/UNC/server/share/x")]
    [InlineData("", null)]
    [InlineData("x", null)]
    [InlineData("/C:/x", null)]
    [InlineData("C:", null)]
    [InlineData("C:x", null)]
    [InlineData(@"C:\a;D:\b", null)]
    [InlineData(@"C:\a;b", null)]
    [InlineData(@"C:\\Users\\.*", null)]
    [InlineData("s:/usr:/opt:", null)]
    [InlineData(@"\d+", null)]
    [InlineData(@"\\d+\\s", null)]
    [InlineData(@"\\\\server\\share", null)]
    [InlineData(@"\\server", null)]
    [InlineData(@"\\.\pipe\x", null)]
    [InlineData(@"\\?\Volume{1}\x", null)]
    public void AnArgumentThatIsAWholePathIsOneOfLinux(string argument, string? given)
    {
        Assert.All((bool[])[false, true], isOfAClient =>
        {
            Assert.Equal([given ?? argument], UserInWww(isOfAClient).TakeArguments([argument]));
            Assert.Equal(given ?? argument, UserInWww(isOfAClient).TakeVariable(argument));
        });
    }

    /// <summary>
    /// So is one in an option, and one from a directory that something is at, or may well be made at: then nothing has to
    /// be known of it. Anything else may be no path.
    /// </summary>
    [Theory]
    [InlineData(@"--file=C:\x", "--file=/C:/x")]
    [InlineData(@"-oC:\x", "-o/C:/x")]
    [InlineData(@"-file=C:\x", "-file=/C:/x")]
    [InlineData(@"@C:\x", "@/C:/x")]
    [InlineData(@"--root=C:\", "--root=/C:/")]
    [InlineData(@"--drive=C:", null)]
    [InlineData("-", null)]
    [InlineData("--", null)]
    [InlineData(@"-\", null)]
    [InlineData("@", null)]
    [InlineData(@"..\old.db", "../old.db")]
    [InlineData(@"--file=..\tls\key.pem", "--file=../tls/key.pem")]
    [InlineData(@"-o..\tls\key.pem", "-o../tls/key.pem")]
    [InlineData(@"@..\old.db", "@../old.db")]
    [InlineData(@"..\", "../")]
    [InlineData(@"..\..\", null)]
    [InlineData(@".\sub", "./sub")]
    [InlineData(@"sub\old.c", "sub/old.c")]
    [InlineData(@"conf\my.conf", null)]

    // (with the long name for a short one, by which the program would find nothing)
    [InlineData(@"--file=C:\LONGNA~1\x", "--file=/C:/long name/x")]
    [InlineData(@"..\LONGNA~1", "../long name")]
    [InlineData("-o../LONGNA~1/x", "-o../long name/x")]
    [InlineData("LONGNA~1", "long name")]
    [InlineData("x~", null)]
    [InlineData("file=LONGNA~1", null)]

    // (to be made)
    [InlineData(@"..\new.db", "../new.db")]
    [InlineData(@"--file=..\tls\new.pem", "--file=../tls/new.pem")]
    [InlineData(@".\new.db", "./new.db")]
    [InlineData(@"..\new", null)]
    [InlineData(@"sub\..\..\new.db", "sub/../../new.db")]
    [InlineData(@"..\none\new.db", null)]
    [InlineData(@"sub\new.db", "sub/new.db")]
    [InlineData(@"sub\a.m3u8", "sub/a.m3u8")]
    [InlineData(@"sub\new", null)]
    [InlineData(@"none\new.db", null)]
    [InlineData(@"sub\%03d.png", "sub/%03d.png")]
    [InlineData(@"..\%03d.png", "../%03d.png")]
    [InlineData(@"none\%03d.png", null)]

    // (an expression, and what is printed)
    [InlineData(@".\d", null)]
    [InlineData(@"..\d+", null)]
    [InlineData(@"..\1x", null)]
    [InlineData(@".\bword", null)]
    [InlineData(@"--format=.\t%s.%s", null)]
    [InlineData(@"x:\n", null)]
    [InlineData(@"..\d{2}", null)]
    [InlineData(@"sub\.c", null)]
    [InlineData(@"sub\nx", null)]
    [InlineData(@"sub\w+.c", null)]
    [InlineData(@"sub\nDone. Next", null)]
    [InlineData(@"sub\n%d", null)]

    // (the program may have it for data)
    [InlineData(@"file=C:\x", null)]
    [InlineData(@"file=..\old.db", null)]
    [InlineData(@"{""file"":""C:\\tls\\key.pem""}", null)]
    public void WhatAnArgumentNamesIsWrittenAsOnLinux(string argument, string? given)
    {
        Assert.Equal(["-x", given ?? argument], UserInWww().TakeArguments(["-x", argument]));
        Assert.Equal(argument, UserInWww().TakeVariable(argument));
    }

    /// <summary>A program may look for one file in the directory that another argument names, which is where the user has it.</summary>
    [Theory]
    [InlineData(@"C:\data", @"conf\my.conf", "/C:/data", "conf/my.conf")]
    [InlineData(@"..\data", @"conf\%03d.png", "../data", "conf/%03d.png")]
    [InlineData(@"--prefix=C:\data", @"--file=conf\my.conf", "--prefix=/C:/data", "--file=conf/my.conf")]
    [InlineData("C:/data", @"conf\new.conf", "/C:/data", "conf/new.conf")]
    [InlineData("C:/data", @"none\new.conf", "/C:/data", @"none\new.conf")]
    public void AnArgumentMayBeInTheDirectoryOfAnother(string directory, string argument, string givenDirectory, string given) =>
        Assert.Equal([givenDirectory, given], UserInWww().TakeArguments([directory, argument]));

    /// <summary>To look for a file takes a while on Windows, and a program may be started with all files of a directory.</summary>
    [Fact]
    public void ManyArgumentsAreLookedForOnlyAFewTimes()
    {
        const int Count = 1000;
        int looks = 0;
        var user = new WindowsUser(s_www, parts =>
        {
            looks++;
            return parts[^1].StartsWith("directory", StringComparison.Ordinal) ? true : null;
        }, static (_, path) => path);
        string[] arguments = [.. Enumerable.Range(0, Count).SelectMany(static i => (string[])[$@"none\x{i}", $"directory{i}", $@"--file=directory{i}\x"])];
        Assert.Equal(arguments, user.TakeArguments(arguments));
        Assert.InRange(looks, Count, 5 * arguments.Length);
    }

    /// <summary>
    /// What is no path of Linux in the argument that the program has, and what it leads to where the program opens that, or
    /// puts its directory before it, or something behind it.
    /// </summary>
    [Theory]
    [InlineData(@"none\x.db", @"none\x.db", "C:|www|none|x.db")]
    [InlineData(@"none\x.db", @"none\x.db-journal", "C:|www|none|x.db-journal")]
    [InlineData(@"none\x.db", @"none\", null)]
    [InlineData(@"none\x.db", "none", "C:|www|none")]
    [InlineData(@"none\a\x.db", @"none\a", "C:|www|none|a")]
    [InlineData(@"none\a/x.db", @"none\a", "C:|www|none|a")]
    [InlineData(@"none/a\x.db", @"none/a\x.db", "C:|www|none|a|x.db")]
    [InlineData(@"none\x.db", @"none\y.db", null)]
    [InlineData(@"none\x.db", @"none\x.dbz", null)]
    [InlineData(@"none\x.db", @"none\x.db/y", null)]
    [InlineData(@"none\x.db", @"none\x.db-private/y", null)]
    [InlineData(@"none\x.db", @"none\x.db\y", null)]
    [InlineData(@"none\x.db", @"none\x.db/../y", null)]
    [InlineData(@"none\x.db", @"none\x.db-/..\y", null)]
    [InlineData(@"none\x.db", @"html/none\x.db", null)]
    [InlineData(@"--file=none\x.db", @"none\x.db-journal", "C:|www|none|x.db-journal")]

    // (just that, where it leaves the directory)
    [InlineData(@"..\new", @"..\new", "C:|new")]
    [InlineData(@"..\new", @"..\new-journal", null)]
    [InlineData(@"..\new", @"..\new/x", null)]
    [InlineData(@"..\none\x.db", @"..\none\x.db", "C:|none|x.db")]
    [InlineData(@"..\none\x.db", @"..\none", null)]
    [InlineData(@"none\..\..\new", @"none\..\..\new.x", null)]

    // (in an argument, and just that)
    [InlineData(@"if=C:\data\x.db", @"C:\data\x.db", "C:|data|x.db")]
    [InlineData(@"if=C:\data\x.db", @"C:\data\x.db-journal", null)]
    [InlineData(@"if=C:\data\x.db", @"C:\data", null)]
    [InlineData("if=C:/data/x.db", "C:/data/x.db", "C:|data|x.db")]
    [InlineData(@"if=..\x.db", @"..\x.db", "C:|x.db")]
    [InlineData(@"if=\\server\share\x", @"\\server\share\x", "UNC|server|share|x")]
    [InlineData(@"file=@C:\x;type=text/plain", @"C:\x", "C:|x")]
    [InlineData(@"file=@""C:\x"";type=text/plain", @"C:\x", "C:|x")]
    [InlineData(@"concat:C:\x|..\y", @"..\y", "C:|y")]
    [InlineData(@"concat:C:\x|..\y", @"C:\x", "C:|x")]
    [InlineData(@"none\..\x", @"..\x", null)]

    // (behind the program's directory)
    [InlineData(@"if=C:\data\x.db", @"/C:/www/C:\data\x.db", "C:|data|x.db")]
    [InlineData(@"if=C:\data\x.db", @"/C:/www/html/C:\data\x.db", null)]
    [InlineData(@"if=C:\data\x.db", @"/C:/www//C:\data\x.db", null)]
    [InlineData(@"if=C:\data\x.db", @"/C:/wwwC:\data\x.db", null)]
    [InlineData(@"..\none\x.db", @"/C:/www/..\none\x.db", "C:|none|x.db")]
    [InlineData(@"..\none\x.db", @"/C:/other/..\none\x.db", null)]
    public void WhatTheUserWroteIsReadAsOnWindows(string argument, string path, string? parts)
    {
        LeadsTo(parts, path, ["-x", argument]);

        // (once the program has gone to a directory, if only to the one that it was in, all may be what it is asked for)
        LeadsTo(path.Contains('\\') || path.Contains("C:", StringComparison.Ordinal) ? null : parts, path, ["-x", argument], isElsewhere: true);
    }

    /// <summary>What is in a directory that a program makes by such a name, and for a file what is beside it, is known as well.</summary>
    [Fact]
    public void AProgramMayMakeWhatItsUserNames()
    {
        const string Directory = @"none\x";
        bool? isDirectory = null;
        var user = new WindowsUser(s_www, parts => parts is ["C:", "www", "none", "x"] ? isDirectory : null, static (_, path) => path);
        Assert.Equal([Directory], user.TakeArguments([Directory]));
        Assert.Equal((0, Directory.Length), user.FindIn(Directory, s_www));
        (bool? IsDirectory, string Path, bool IsKnown)[] asked =
        [
            (null, "x-journal", true), (null, "x/a", false), (false, "x-journal", true), (false, "x/a", false), (false, "x.b/a", false),
            (true, "x/a", true), (true, "x/a/b", true), (true, "x/", true), (true, "x/../a", false), (true, "x/a/../../b", false), (true, "x-journal", false),
        ];
        Assert.All(asked, each =>
        {
            isDirectory = each.IsDirectory;
            Assert.Equal((each, each.IsKnown ? (0, Directory.Length) : (0, 0)), (each, user.FindIn(@"none\" + each.Path, s_www)));
        });
    }

    /// <summary>
    /// The user of a server names files of its own, and it is asked for what is like that, in the directory that it is
    /// started in: that does not come to the server's files, nor to what is beside them.
    /// </summary>
    [Theory]
    [InlineData(@"..\tls\key.pem", @"..\tls\key.pem")]
    [InlineData(@"..\tls\key.pem", @"..\tls\key.pem.old")]
    [InlineData(@"..\tls\new.pem", @"..\tls\new.pem")]
    [InlineData(@"--key=..\tls\key.pem", @"..\tls\key.pem")]
    [InlineData(@"--key=C:\tls\key.pem", @"C:\tls\key.pem")]
    [InlineData(@"--root=..\www", @"..\www-private/secret.txt")]
    [InlineData(@"--root=..\www", @"..\www/../secret.txt")]
    [InlineData(@"--root=C:\www", @"C:\www.bak")]
    [InlineData(@"--root=C:\", @"C:\tls/key.pem")]
    [InlineData(@"--root=C:\", @"C:/tls/key.pem")]
    [InlineData(@"..\", @"..\old.db")]
    [InlineData(@"..\", @"..\/old.db")]
    [InlineData(@"..\..\", @"..\..\/tls/key.pem")]
    [InlineData(@"--drive=C:", "C:/tls/key.pem")]
    [InlineData(@"--drive=C:", "C:")]
    [InlineData(@"drive=C:\", @"C:\/tls/key.pem")]
    [InlineData(@"mount=/x:..\tls", @"..\tls")]
    [InlineData(@"mount=/x:..\tls", @"..\tls/key.pem")]
    [InlineData(@"--log=""\""%r\""""", @"\C:/tls/key.pem")]
    [InlineData(@"a|\|b", @"\C:/tls/key.pem")]
    [InlineData(@"--sep=\", @"\C:/tls/key.pem")]
    [InlineData(@"{""a"":""\""x\""""}", @"\C:/tls/key.pem")]
    [InlineData(@"\C:\", @"\C:\tls/key.pem")]
    [InlineData(@"\x", @"\x")]
    [InlineData(@"x=\\", @"\\/C:/tls/key.pem")]
    [InlineData(@"x=\\.\pipe\x", @"\\.\pipe\x")]
    [InlineData(@"x=\\?\C:\x", @"\\?\C:\x")]
    [InlineData(@"sub\%03d.png", @"sub\001.png")]
    public void WhatIsLikeAnArgumentIsNoneOfTheUsers(string argument, string asked) =>
        Assert.All((string[])["", "/C:/www/"], before => LeadsTo(null, before + asked, ["-x", argument]));

    /// <summary>A web server hands on in arguments and variables what somebody asks it for.</summary>
    [Fact]
    public void WhatAWebServerHandsOnIsOfItsClient()
    {
        var user = UserInWww(isOfAClient: true);
        Assert.Equal([@"..\old.db", @"..\none\x.db", "/UNC/server/share"], user.TakeArguments([@"..\old.db", @"..\none\x.db", @"\\server\share"]));
        Assert.Equal(("/C:/www/x.php", "/UNC/server/share/x"), (user.TakeVariable(@"C:\www\x.php"), user.TakeVariable(@"\\server\share\x")));
        Assert.Equal((0, 0), user.FindIn(@"..\none\x.db", s_www));
        Assert.False(user.MayAsk(["UNC", "server", "share"]));
    }

    /// <summary>What it leads to for a library, whose paths are its caller's: C# code writes them as Windows does, and joins them.</summary>
    [Theory]
    [InlineData(@"C:\data\x.db", "C:|data|x.db")]
    [InlineData("C:/data/x.db", "C:|data|x.db")]
    [InlineData(@"\\server\share\x", "UNC|server|share|x")]
    [InlineData(@"\\?\C:\data\x.db", "C:|data|x.db")]
    [InlineData(@"..\sub/../x.db", "C:|x.db")]
    [InlineData(@"data/db\x.db", "C:|www|data|db|x.db")]
    [InlineData(@"C:/data\db/a\x.db", "C:|data|db|a|x.db")]
    [InlineData(@"data/../db\x.db", "C:|www|db|x.db")]
    [InlineData(@"/C:/data\x.db", "C:|data|x.db")]
    [InlineData(@"/C:/www/C:\data\x.db", "C:|data|x.db")]
    [InlineData("/C:/www/C:/data/x.db", "C:|data|x.db")]
    [InlineData(@"/C:/www/..\x.db", "C:|x.db")]
    [InlineData("/C:/www/x.db", "C:|www|x.db")]
    [InlineData("/C:/www/html/C:/x", null)]
    [InlineData("/C:/wwwC:/x", null)]
    [InlineData("/C:/www//C:/x", null)]
    [InlineData("html/C:/x", null)]
    [InlineData(@"C:\www\C:\x", null)]
    [InlineData(@"html/..\conf\x", null)]
    [InlineData(@"html/a\..\..\x", null)]
    [InlineData(@"html/a\C:\x", null)]
    [InlineData(@"\\.\pipe\x", null)]
    public void ALibraryTakesThePathsOfItsCaller(string path, string? parts) => LeadsTo(parts, path, arguments: null);

    private static readonly string[] s_www = ["C:", "www"];

    /// <summary>The user of a program that starts in <c>/C:/www</c>, among some files.</summary>
    private static WindowsUser UserInWww(bool isOfAClient = false) => new(s_www, static parts => string.Join('|', parts) switch
    {
        "C:" or "C:|www" or "C:|www|sub" or "C:|tls" or "C:|data" or "C:|data|conf" => true,
        "C:|old.db" or "C:|LONGNA~1" or "C:|tls|key.pem" or "C:|www|sub|old.c" or "C:|data|conf|my.conf" => false,
        _ => null,
    }, static (_, path) => string.Join('/', path.Split('/').Select(static name => name == "LONGNA~1" ? "long name" : name)), isOfAClient);

    /// <param name="arguments">Those of a program that is in <c>/C:/www</c>, or null for a library.</param>
    /// <param name="isElsewhere">Whether the program has gone there, and did not start in it.</param>
    private static void LeadsTo(string? parts, string path, string[]? arguments, bool isElsewhere = false)
    {
        var user = arguments is null ? null : UserInWww();
        user?.TakeArguments(arguments!);
        string[] from = isElsewhere ? [.. s_www] : s_www;
        var errno = WindowsPaths.Follow(from, path, user?.FindIn(path, from) ?? WindowsPaths.FindOfCSharp(path, "/C:/www"), out string[] found);
        bool leads = errno == LinuxErrno.None && user?.MayAsk(found) != false;
        Assert.Equal((path, parts), (path, leads ? string.Join('|', found) : null));
    }

    /// <summary>The host has a file of its own there (<c>/proc/self/auxv</c>), for which it asks by the names.</summary>
    [Fact]
    public void WhatIsInNoDriveHasItsNames()
    {
        Assert.Equal(LinuxErrno.NoEntry, WindowsPaths.Follow(s_www, "/proc/./self/fd/../auxv", default, out string[] found));
        Assert.Equal(["proc", "self", "auxv"], found);
    }

    [Fact]
    public void WhatIsNoPathIsRefused()
    {
        SkipUnlessWindows();
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("load", "/etc/passwd").Result);
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("save", "/file.txt").Result);
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("load", $@"{_directory}\none.txt").Result);
        Assert.Equal(-(int)LinuxErrno.NotDirectory, Call("load", $@"{_directory}\file.txt\none").Result);

        // (a stream of the file, a path from the directory that the process has on a drive, and a drive in a directory)
        Assert.All((string[])[$@"{_directory}\file.txt:stream", "C:file.txt", $"{OfTheLibrary}/C:/Windows/win.ini", $@"{OfTheLibrary}/none/..\file.txt"], path =>
        {
            Assert.Equal(-(int)LinuxErrno.NoEntry, Call("load", path).Result);
            Assert.Equal(-(int)LinuxErrno.Invalid, Call("save", path).Result);
        });
        Assert.Equal(["file.txt"], Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    /// <summary>
    /// A server looks through what it is asked for as a program for Linux does, for which <c>C:</c> and <c>..\x</c> are
    /// names, and puts it behind the name of its directory, whichever way that was given to it.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void WhatAServerIsAskedForStaysInItsDirectory(AddressModel model)
    {
        SkipUnlessWindows();
        using var server = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>

            static char asked[20][500];

            static void serve(const char *root)
            {
                char path[2000];
                for (int i = 0; *asked[i]; i++) {
                    if (root) sprintf(path, "%s/%s", root, asked[i]);
                    else strcpy(path, asked[i] + (asked[i][0] == '/'));
                    int file = open(path, O_RDONLY), read = file < 0 ? errno : 0;
                    int made = open(path, O_WRONLY | O_CREAT, 0600), written = made < 0 ? errno : 0;
                    struct stat status;
                    int found = stat(path, &status) ? errno : 0, moved = rename("moved", path) ? errno : 0;
                    int directory = mkdir(path, 0700) ? errno : 0;
                    printf("%d %d %d %d %d\n", read, written, found, moved, directory);
                    close(file), close(made);
                }
            }

            int main(int count, char **arguments)
            {
                for (int i = 0; scanf("%499s", asked[i]) == 1; i++) { }
                for (int i = 1; i < count; i++) serve(arguments[i]);

                // (a server may be in the very directory that it serves)
                chdir("html");
                serve(0);
                serve(".");
                serve(getcwd(0, 0));

                // (what an archive has links lead to)
                for (int i = 0; *asked[i]; i++) printf("%d ", asked[i][0] == '/' || symlink(asked[i], "link") ? errno : 0);
                return 0;
            }
            """,
            model);
        string html = Path.Combine(_directory, "html"), outside = Path.Combine(_directory, "file.txt"), slashes = _directory.Replace('\\', '/');
        Directory.CreateDirectory(Path.Combine(html, "sub"));
        File.WriteAllText(Path.Combine(html, "sub", ".env"), "");
        File.WriteAllText(Path.Combine(_directory, "moved"), "moved");
        string[] asked =
        [
            outside, $"{slashes}/file.txt", $@"{_directory}/file.txt", $@"..\file.txt", $@"sub\..\..\file.txt", $@"\..\file.txt", $@"sub/..\..\file.txt",
            @"sub\.env", $@"\\?\{outside}", "C:", "file.txt:stream", $"/{slashes}/file.txt",
        ];
        string[] roots = ["html", "./html", $"{OfTheLibrary}/html", $"{slashes}/html", html, @".\html", $@"..\{Path.GetFileName(_directory)}\html"];
        server.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        server.Host.CurrentDirectory = _directory;
        server.Host.Arguments.AddRange(roots);
        server.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', asked)));
        Assert.Equal(0, server.Run());

        Assert.Equal((string.Concat([.. Enumerable.Repeat("2 22 2 22 22\n", (roots.Length + 3) * asked.Length), .. Enumerable.Repeat("22 ", asked.Length)]), ""), (server.Output, server.Error));
        Assert.Equal(["file.txt", "moved"], Directory.GetFiles(_directory).Select(Path.GetFileName).Order());
        Assert.Equal(["content", "moved"], Directory.GetFiles(_directory).Order().Select(File.ReadAllText));
        Assert.Equal([@"html\sub", @"html\sub\.env"], Directory.GetFileSystemEntries(html, "*", SearchOption.AllDirectories).Select(each => Path.GetRelativePath(_directory, each)).Order());
    }

    /// <summary>
    /// The arguments of a server name files that nobody is to have, with a <c>\</c>: none is found by asking for the same,
    /// or for what is like it, in the directory that the server starts in, whichever way it opens what is in there.
    /// </summary>
    [Fact]
    public void WhatTheArgumentsOfAServerNameIsNotServed()
    {
        SkipUnlessWindows();
        using var server = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <unistd.h>

            static char asked[20][500];

            static int look(int directory, const char *path)
            {
                int file = openat(directory, path, O_RDONLY);
                return file < 0 ? errno : close(file);
            }

            int main(void)
            {
                char path[2000], from[1000];
                for (int i = 0; scanf("%499s", asked[i]) == 1; i++) { }
                getcwd(from, sizeof from);
                for (int moved = 0; moved < 2; moved++) {
                    int directory = open(".", O_RDONLY | O_DIRECTORY);
                    for (int i = 0; *asked[i]; i++) {
                        sprintf(path, "%s/%s", from, asked[i]);
                        printf("%d %d %d\n", look(AT_FDCWD, asked[i]), look(directory, asked[i]), look(AT_FDCWD, path));
                    }
                    if (chdir(".")) return 1;
                }
                return 0;
            }
            """);
        foreach (string directory in (string[])["www", "www-private", "tls"])
        {
            Directory.CreateDirectory(Path.Combine(_directory, directory));
        }

        Assert.All((string[])["secret.txt", "www.bak", @"www-private\secret.txt", @"tls\key.pem", @"www\index.txt"], name => File.WriteAllText(Path.Combine(_directory, name), ""));
        string slashes = _directory.Replace('\\', '/');
        string[] asked =
        [
            @"..\tls\key.pem", $@"{_directory}\tls\key.pem", @"..\www-private/secret.txt", @"..\www.bak", $@"{_directory}\www.bak", @"..\secret.txt",
            @"..\/secret.txt", $@"\{slashes}/secret.txt", $"{slashes}/secret.txt", $@"{slashes[..2]}\{slashes[3..]}/secret.txt", "index.txt",
        ];
        server.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        server.Host.CurrentDirectory = Path.Combine(_directory, "www");
        server.Host.Arguments.AddRange(
        [
            "--key", @"..\tls\key.pem", $@"--key={_directory}\tls\key.pem", @"..\www", $@"--root={_directory}\www", @"..\", $@"--root={slashes[..2]}\", $"--drive={slashes[..2]}",
            @"--log=""\""%r\""""", @"a|\|b", @"--sep=\", @"{""a"":""\""x\""""}", @"mount=/tls:..\tls",
        ]);
        server.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', asked)));
        Assert.Equal(0, server.Run());
        Assert.Equal((string.Concat(Enumerable.Repeat(string.Concat(asked.Select(static each => each == "index.txt" ? "0 0 0\n" : "2 2 2\n")), 2)), ""), (server.Output, server.Error));
    }

    /// <summary>A program finds the files that its user names, however it opens them.</summary>
    [Fact]
    public void AProgramFindsWhatItsUserNames()
    {
        SkipUnlessWindows();
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <limits.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <unistd.h>

            static void show(const char *path)
            {
                char text[100] = "";
                FILE *file = fopen(path, "r");
                if (file) fgets(text, sizeof(text), file), fclose(file);
                else sprintf(text, "%d", errno);
                printf(" %s", text);
            }

            int main(int count, char **arguments)
            {
                char directory[PATH_MAX], path[2 * PATH_MAX];
                getcwd(directory, sizeof(directory));
                for (int i = 0; i < count; i++) {
                    const char *name = i ? arguments[i] : getenv("NAMED"), *value = strchr(name, '=');
                    printf("%s", name);
                    if (value) name = value + 1;
                    show(name);
                    if (name[0] != '/') sprintf(path, "%s/%s", directory, name), show(path);
                    show(realpath(name, path) ? path : "none");
                    puts("");
                }
                return 0;
            }
            """);
        Directory.CreateDirectory(Path.Combine(_directory, "inner"));
        File.WriteAllText(Path.Combine(_directory, "inner", "inner.txt"), "inside");
        string whole = Path.Combine(_directory, "file.txt"), slashes = whole.Replace('\\', '/');
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = Path.Combine(_directory, "inner");
        program.Host.EnvironmentVariables["NAMED"] = whole;
        program.Host.Arguments.AddRange([whole, slashes, @"..\file.txt", "../file.txt", @".\inner.txt", $"--file={whole}", $"--file={slashes}", @"--file=..\file.txt", $"if={whole}", $"if={slashes}", @"if=..\file.txt", @"..\none.txt", @"..\none"]);
        Assert.Equal(0, program.Run());
        Assert.Equal(
        [
            $"/{slashes} content content", $"/{slashes} content content", $"/{slashes} content content",
            "../file.txt content content content", "../file.txt content content content", "./inner.txt inside inside inside",
            $"--file=/{slashes} content content", $"--file=/{slashes} content content", "--file=../file.txt content content content",

            // (just the text is known here, and not the directories on the way, which a C library looks at)
            $"if={whole} content content content", $"if={slashes} content content 2", @"if=..\file.txt content content content",
            "../none.txt 2 2 2", @"..\none 2 2 2", "",
        ], program.Output.Split('\n'));
    }

    /// <summary>Windows takes the host's paths as they are, but for those that name something else than a file.</summary>
    [Theory]
    [InlineData("", @"\\?\", true)]
    [InlineData("C:", @"\\?\C:\", false)]
    [InlineData("C:|x|y. ", @"\\?\C:\x\y. ", false)]
    [InlineData("UNC", @"\\?\UNC", true)]
    [InlineData("UNC|server", @"\\?\UNC\server", true)]
    [InlineData("UNC|server|share", @"\\?\UNC\server\share", false)]
    [InlineData("UNC|server|share|x", @"\\?\UNC\server\share\x", false)]
    [InlineData("tmp", @"\\?\C:\Temp\", false)]
    [InlineData("tmp|x", @"\\?\C:\Temp\x", false)]
    [InlineData("dev", @"\\?\dev", true)]
    [InlineData("dev|stdout", @"\\?\dev\stdout", false)]
    [InlineData("dev|fd|1", @"\\?\dev\stdout", false)]
    [InlineData("dev|null", @"\\.\NUL", false)]
    [InlineData("dev|urandom", @"\\?\dev\urandom", false)]
    public void TheHostHasAPathThatIsTakenAsItIs(string parts, string expected, bool isOfTheProgramAlone)
    {
        string hostPath = WindowsPaths.HostPathOf(parts.Split('|', StringSplitOptions.RemoveEmptyEntries), @"C:\Temp\");
        Assert.Equal((expected, isOfTheProgramAlone), (hostPath, WindowsPaths.IsOfTheProgramAlone(hostPath)));
    }

    [Theory]
    [InlineData(@"C:\data", @"\\?\C:\data")]
    [InlineData(@"\\server\share", @"\\?\UNC\server\share")]
    [InlineData(@"\\?\C:\data", @"\\?\C:\data")]
    public void ADirectoryForARootIsTakenAsItIs(string root, string expected) => Assert.Equal(expected, WindowsPaths.AsItIs(root));

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string path, char[] name, uint length);

    /// <summary>The path of a file with the name in it that the file system has made for the file's, or the same where it makes none.</summary>
    private static string ShortPathOf(string path)
    {
        char[] name = new char[1000];
        return new string(name, 0, (int)GetShortPathNameW(path, name, (uint)name.Length));
    }

    /// <summary>
    /// Windows finds a file by other names than the one that it has. A program that refuses <c>/deny</c> to everybody
    /// does not know them, so it finds nothing by them; nor does it make what other programs could not take away.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileHasNoOtherNames(bool isRoot)
    {
        SkipUnlessWindows();
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <sys/stat.h>
            #include <unistd.h>

            int main(void)
            {
                char path[1000];
                while (scanf("%999[^\n]%*c", path) == 1) {
                    struct stat status;
                    int found = stat(path, &status) ? errno : 0;
                    int file = open(path, O_RDONLY), read = file < 0 ? errno : 0;
                    int made = open(path, O_WRONLY | O_CREAT, 0600), written = made < 0 ? errno : 0;
                    close(file), close(made);
                    int moved = rename("moved", path) ? errno : 0, directory = mkdir(path, 0700) ? errno : 0;
                    printf("%d %d %d %d %d %s\n", found, read, written, moved, directory, path);
                }
                return 0;
            }
            """);
        string directory = Path.Combine(_directory, "long directory"), file = Path.Combine(directory, "long file name.txt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "content");
        File.WriteAllText(Path.Combine(_directory, "moved"), "");
        List<string> names = ["file.txt.", "file.txt ", "file.txt. .", "./file.txt.", "long directory./long file name.txt", "none."];

        // (from Windows 11 on, a device's name in a directory is one like others)
        string device = Path.Combine(_directory, "con");
        names.AddRange(Path.GetFullPath(device) == device ? [] : ["con"]);

        // (Windows takes a space only from the end of a path, so that this is just a directory that is none)
        const string InNone = "long directory /long file name.txt";

        // (not every volume makes short names)
        string shortDirectory = Path.GetFileName(ShortPathOf(directory)), shortFile = Path.GetFileName(ShortPathOf(file));
        names.AddRange(shortDirectory == "long directory" ? [] : [shortDirectory, $"{shortDirectory}/long file name.txt", $"{shortDirectory}/none", $"long directory/{shortFile}"]);

        program.Host.RootDirectory = isRoot ? _directory : LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = isRoot ? "/" : _directory;
        program.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', [.. names, InNone, "file.txt"]) + "\n"));
        Assert.Equal(0, program.Run());
        Assert.Equal(
            [.. names.Select(static name => $"2 2 22 22 22 {name}"), $"2 2 2 2 2 {InNone}", "0 0 0 0 17 file.txt", ""],
            program.Output.Split('\n'));
        Assert.Equal(["file.txt", "long directory", @"long directory\long file name.txt"], EntriesOf(_directory));
    }

    private static string[] EntriesOf(string directory) =>
        [.. Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories).Select(each => Path.GetRelativePath(directory, each)).Order(StringComparer.Ordinal)];

    /// <summary>Those that a user writes have been the file's for longer than the program is there.</summary>
    [Fact]
    public void AUserMayWriteShortNames()
    {
        SkipUnlessWindows();
        string directory = Path.Combine(_directory, "long directory"), file = Path.Combine(directory, "long file name.txt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "content");
        string shortFile = ShortPathOf(file), name = Path.GetFileName(ShortPathOf(directory));
        Assert.SkipWhen(name == "long directory", "This volume makes no short names.");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <unistd.h>

            int main(int count, char **arguments)
            {
                char text[1000];
                printf("%s\n", getcwd(text, sizeof(text)));
                printf("%s\n", getenv("NAMED"));
                for (int i = 1; i < count; i++) {
                    char *path = strchr(arguments[i], '=') ? strchr(arguments[i], '=') + 1 : arguments[i];
                    FILE *file = fopen(path, "r");
                    printf("%s %s\n", arguments[i], file ? fgets(text, sizeof(text), file) : strerror(errno));
                }
                return 0;
            }
            """);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = Path.GetDirectoryName(shortFile)!;
        program.Host.EnvironmentVariables["NAMED"] = Path.GetDirectoryName(shortFile)!;
        string argument = $@"--file=..\{name}\{Path.GetFileName(shortFile)}", other = $"../{name}/{Path.GetFileName(shortFile)}";
        string inside = $"if={other}";
        program.Host.Arguments.AddRange([shortFile, argument, other, inside]);
        Assert.Equal(0, program.Run());
        Assert.Equal(
            [
                $"{OfTheLibrary}/long directory", $"{OfTheLibrary}/long directory", $"{OfTheLibrary}/long directory/long file name.txt content",
                "--file=../long directory/long file name.txt content", "../long directory/long file name.txt content", $"{inside} content", "",
            ],
            program.Output.Split('\n'));
        Assert.Equal((0, "content"), Call("load", shortFile));
    }

    /// <summary>
    /// What looks like a short name may be a file's own, which is meant then: also where a directory that another argument
    /// names has a file with that for its short name.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnArgumentIsAFilesOwnNameBeforeItIsAShortOne(bool isThere)
    {
        SkipUnlessWindows();
        string other = Path.Combine(_directory, "archive", "long file name.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "other");
        string name = Path.GetFileName(ShortPathOf(other));
        Assert.SkipWhen(name == "long file name.txt", "This volume makes no short names.");
        if (isThere)
        {
            File.WriteAllText(Path.Combine(_directory, name), "content");
        }

        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <stdio.h>
            #include <string.h>

            int main(int count, char **arguments)
            {
                char text[1000];
                FILE *file = fopen(arguments[2], "r");
                printf("%s %s", arguments[2], file ? fgets(text, sizeof(text), file) : strerror(errno));
                return 0;
            }
            """);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;
        program.Host.Arguments.AddRange(["archive", name]);
        Assert.Equal(0, program.Run());
        Assert.Equal(isThere ? $"{name} content" : "long file name.txt No such file or directory", program.Output);
    }

    /// <summary>Who makes a link may write a short name in it, and the program is to find what it leads to by what it reads there.</summary>
    [Fact]
    public void ALinkTellsLongNames()
    {
        SkipUnlessWindows();
        string directory = Path.Combine(_directory, "long directory");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "file.txt"), "content");
        string shortDirectory = ShortPathOf(directory);
        Assert.SkipWhen(Path.GetFileName(shortDirectory) == "long directory", "This volume makes no short names.");

        // (a junction, which every user may make)
        string link = Path.Combine(_directory, "link");
        using (var made = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", link, shortDirectory]) { RedirectStandardOutput = true })!)
        {
            made.StandardOutput.ReadToEnd();
            made.WaitForExit();
        }

        Assert.SkipWhen(new DirectoryInfo(link).LinkTarget is null, "This is no Windows that makes junctions.");
        try
        {
            Assert.Equal((0, $"{OfTheLibrary}/long directory"), Call("lead", $"{OfTheLibrary}/link"));
            Assert.Equal((0, $"{OfTheLibrary}/long directory/file.txt"), Call("resolve", $"{OfTheLibrary}/link/file.txt"));
            Assert.Equal((0, "content"), Call("load", $"{OfTheLibrary}/link/file.txt"));
        }
        finally
        {
            // (not left to Dispose: .NET 10 takes a junction inside of what it deletes for a volume's mount point, and throws)
            Directory.Delete(link);
        }
    }

    /// <summary><c>nul</c> is a device where a user names it, or C# code, and otherwise a name as others.</summary>
    [Theory]
    [InlineData("NUL", "", "0 0 0")]
    [InlineData("--output=nul", "", "0 0 0")]
    [InlineData("-onul", "", "0 0 0")]
    [InlineData("null", "null", "0 0 1")]
    [InlineData("x", "nul", "22 2 2")]
    [InlineData("x", "sub/nul", "22 2 2")]
    [InlineData("x", "/dev/null", "0 0 0")]
    public void WhatIsWrittenToNulIsNowhere(string argument, string path, string expected)
    {
        SkipUnlessWindows();
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <stdio.h>
            #include <string.h>
            #include <unistd.h>

            int main(int count, char **arguments)
            {
                static char given[100];
                const char *value = strchr(arguments[1], '=');
                const char *path = scanf("%99s", given) == 1 ? given : value ? value + 1 : arguments[1] + (arguments[1][0] == '-' ? 2 : 0);
                FILE *file = fopen(path, "w");
                printf("%d ", !file ? errno : fputs("text", file) < 0 || fclose(file) ? 100 : 0);
                file = fopen(path, "r");
                printf("%d ", !file ? errno : 0);
                printf("%d", !file ? errno : fgetc(file) == 't');
                return 0;
            }
            """);
        Directory.CreateDirectory(Path.Combine(_directory, "sub"));
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;
        program.Host.Arguments.Add(argument);
        program.Host.StandardInput = new MemoryStream(Encoding.UTF8.GetBytes(path));
        Assert.Equal((0, expected), (program.Run(), program.Output));
        Assert.Equal(["file.txt", .. path == "null" ? ["null"] : Array.Empty<string>(), "sub"], EntriesOf(_directory));
        Assert.Equal((0, ""), Call("save", "nul"));
        Assert.Equal((0, ""), Call("load", "NUL"));
    }

    /// <summary>What Linux has in <c>/dev</c> of what a program is started with: another descriptor of the same.</summary>
    [Fact]
    public void AProgramOpensItsStandardStreamsByPaths()
    {
        SkipUnlessWindows();
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <dirent.h>
            #include <errno.h>
            #include <fcntl.h>
            #include <limits.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/stat.h>
            #include <unistd.h>

            static int put(const char *path, const char *how, const char *text)
            {
                FILE *file = fopen(path, how);
                return !file ? errno : fputs(text, file) < 0 || fclose(file) ? 100 : 0;
            }

            static int kind(const char *path)
            {
                struct stat status;
                return stat(path, &status) ? -errno : status.st_mode >> 12;
            }

            static void list(const char *path)
            {
                DIR *directory = opendir(path);
                for (struct dirent *entry; directory && (entry = readdir(directory));) if (entry->d_name[0] != '.') printf("%s:%d ", entry->d_name, entry->d_type);
                puts(directory ? "" : "none");
                if (directory) closedir(directory);
            }

            int main(void)
            {
                char text[PATH_MAX] = "";
                setvbuf(stdout, 0, _IONBF, 0);
                int error = put("/dev/stdout", "a", "by a path\n") | put("/dev/fd/1", "w", "by a number\n") | put("/dev/stderr", "w", "error\n") | put("/dev/null", "w", "nowhere\n");
                FILE *input = fopen("/dev/stdin", "r");
                printf("%d %s", error, input ? fgets(text, sizeof(text), input) : "none\n");

                // (what the program has put in the place of one, where that is, whatever the file is opened with)
                int file = open("own", O_RDWR | O_CREAT, 0600), before = dup(0);
                write(file, "0123", 4), lseek(file, 1, SEEK_SET), dup2(file, 0);
                int other = open("/dev/stdin", O_RDWR | O_CREAT | O_TRUNC | O_APPEND | O_NONBLOCK, 0600);
                write(other, "x", 1), read(file, text, 1), close(other);
                printf("%c %d %d\n", text[0], (int)lseek(0, 0, SEEK_END), fcntl(0, F_GETFL) & (O_APPEND | O_NONBLOCK));
                dup2(before, 0), close(before), close(file);

                printf("%d %d %d %d %d %d\n", kind("/dev"), kind("/dev/null"), kind("/dev/tty"), kind("/dev/stdout"), kind("/dev/fd/3"), kind("/dev/none"));
                printf("%d %d", access("/dev/stdout", W_OK), access("/dev/fd/3", 0) ? errno : 0);
                printf(" %d %d %d", unlink("/dev/null") ? errno : 0, unlink("/dev/urandom") ? errno : 0, chmod("/dev/urandom", 0600) ? errno : 0);
                printf(" %d", rename("own", "/dev/stdout") ? errno : 0);
                printf(" %d", mkdir("/dev/stdout", 0700) ? errno : 0);
                printf(" %d", open("/dev/null", O_WRONLY | O_CREAT | O_EXCL, 0600) < 0 ? errno : 0);
                printf(" %d", open("/dev/stdin", O_WRONLY) < 0 ? errno : 0);
                printf(" %d", open("/dev/stdout/", O_WRONLY) < 0 ? errno : 0);
                printf(" %d", symlink("/dev/stdout", "link") ? errno : 0);
                printf(" %d\n", open("/dev/new", O_WRONLY | O_CREAT, 0600) < 0 ? errno : 0);
                puts(realpath("/dev/../dev/stdout", text) ? text : "none");
                list("/dev"), list("/dev/fd");
                struct stat null;
                printf("%d %d %d %x\n", fstat(open("/dev/null", O_RDWR), &null), null.st_mode >> 12, (int)null.st_size, (int)null.st_rdev);
                close(1);
                return put("/dev/stdout", "w", "closed") != ENOENT;
            }
            """);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;
        program.Host.StandardInput = new MemoryStream("typed\n"u8.ToArray(), writable: false);
        Assert.Equal(0, program.Run());
        Assert.Equal(
        [
            "by a path", "by a number", "0 typed", "2 4 0", "4 2 2 1 -2 -2", "0 2 13 13 1 13 17 17 13 20 1 2", "/dev/stdout",
            "null:0 zero:0 full:0 random:0 urandom:0 tty:0 stdin:0 stdout:0 stderr:0 shm:4 ", "none", "0 2 0 103", "",
        ], program.Output.Split('\n'));
        Assert.Equal("error\n", program.Error);
        Assert.Equal(["file.txt", "own"], EntriesOf(_directory));
        Assert.Equal("0x23", File.ReadAllText(Path.Combine(_directory, "own")));
    }

    [Fact]
    public void TheRootHoldsTheDrives()
    {
        SkipUnlessWindows();
        var (result, names) = Call("list", "/");
        Assert.Equal(0, result);
        Assert.Contains($"{_directory[..2]} ", names);
        Assert.Contains("tmp ", names);
        Assert.Contains("dev ", names);
        Assert.Equal((1, 1, 2), (Call("kind", "/").Result, Call("kind", $"/{_directory[..2]}").Result, Call("kind", OfTheLibrary + "/file.txt").Result));
        Assert.Equal((0, "/"), Call("change", "/"));
        Assert.Equal((0, "/C:"), Call("change", "c:"));
        Assert.Equal((0, "/C:/Windows"), Call("change", "Windows"));

        // (a share is not looked for on the way to it, which other machines would be asked for)
        Assert.Equal((0, "/UNC/server"), Call("change", @"\\server"));
        Assert.Equal((0, "/UNC"), Call("change", ".."));
    }

    [Fact]
    public void TemporaryFilesAreWhereWindowsHasThem()
    {
        SkipUnlessWindows();
        Assert.Equal((0, "text"), Call("temporary", ""));
        string name = Path.GetRelativePath(Path.GetTempPath(), _directory).Replace('\\', '/');
        Assert.Equal((0, "content"), Call("load", $"/tmp/{name}/file.txt"));
    }

    /// <summary>
    /// Whoever starts a program may have asked for no message boxes where it crashes. That is a setting of the whole process,
    /// which Windows changes for a moment as it looks for the long form of a short name (<c>LONGNA~1</c>), and which stays changed where
    /// two threads have it do so at once: no path that a program names may be a reason to look for it, nor may such a name in <c>TMP</c>.
    /// </summary>
    [Fact]
    public void ThreadsThatOpenFilesLeaveTheErrorModeAsItIs()
    {
        SkipUnlessWindows();
        const uint NoBoxes = 0x8003;
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <pthread.h>
            #include <stdio.h>
            #include <sys/socket.h>
            #include <sys/un.h>
            #include <unistd.h>

            static void *opens(void *unused)
            {
                struct sockaddr_un nobody = { AF_UNIX, "nobody" }, nowhere = { AF_UNIX, "none/nobody" };
                for (int i = 0; i < 1000; i++) {
                    if (close(open("file.txt", O_RDONLY))) return "no file";
                    int s = socket(AF_UNIX, SOCK_STREAM, 0);
                    if (s < 0) return "no socket";
                    if (bind(s, (struct sockaddr *)&nowhere, sizeof nowhere) != -1 || errno != ENOENT) return "somewhere";
                    if (connect(s, (struct sockaddr *)&nobody, sizeof nobody) != -1 || errno != ENOENT) return "somebody";
                    close(s);
                }
                return "";
            }

            int main(void)
            {
                pthread_t threads[4];
                void *error;
                for (int i = 0; i < 4; i++) pthread_create(&threads[i], 0, opens, 0);
                for (int i = 0; i < 4; i++) pthread_join(threads[i], &error), printf("%s", (char *)error);
                return 0;
            }
            """,
            AddressModel.Host);

        // (a name that looks like a short one is enough)
        string another = Path.Combine(_directory, "LONGNA~1");
        Directory.CreateDirectory(another);
        File.WriteAllText(Path.Combine(another, "file.txt"), "content");
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = another;

        // (asked for once: other tests are not to find this one's directory there)
        Assert.StartsWith(@"\\?\", HostKernel.TemporaryDirectory);
        string? temporary = Environment.GetEnvironmentVariable("TMP");
        uint before = SetErrorMode(NoBoxes);
        try
        {
            Environment.SetEnvironmentVariable("TMP", another);
            Assert.Equal(0, program.Run());
            Assert.Equal("", program.Output);
            Assert.Equal($"0x{NoBoxes:X}", $"0x{GetErrorMode():X}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMP", temporary);
            SetErrorMode(before);
        }
    }

    [DllImport("kernel32")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32")]
    private static extern uint SetErrorMode(uint mode);

    [Fact]
    public void ALinkLeadsToAPathOfTheLibrarys()
    {
        SkipUnlessWindows();
        try
        {
            File.CreateSymbolicLink(Path.Combine(_directory, "whole"), Path.Combine(_directory, "file.txt"));
        }
        catch (IOException)
        {
            Assert.Skip("Windows lets only some users make symbolic links.");
        }

        Directory.CreateDirectory(Path.Combine(_directory, "inner"));
        File.CreateSymbolicLink(Path.Combine(_directory, "inner", "relative"), @"..\file.txt");
        Assert.Equal((0, $"{OfTheLibrary}/file.txt"), Call("lead", OfTheLibrary + "/whole"));
        Assert.Equal((0, "../file.txt"), Call("lead", OfTheLibrary + "/inner/relative"));

        // (a path of Windows' leads to the same as the library has it, from which its own links are followed)
        Assert.Equal((0, $"{OfTheLibrary}/inner/relative"), Call("lead", $@"{_directory}\inner\relative"));
        Assert.All((string[])["whole", @"inner\relative"], link =>
        {
            Assert.Equal((0, "content"), Call("load", $@"{_directory}\{link}"));
            Assert.Equal((0, $"{OfTheLibrary}/file.txt"), Call("resolve", $@"{_directory}\{link}"));
        });

        // (also from a directory's descriptor, whichever directory the library is in)
        Assert.Equal((0, "/C:/Windows"), Call("change", "/C:/Windows"));
        Assert.Equal((0, ""), Call("start", _directory));
        Assert.Equal((0, $"{OfTheLibrary}/inner/relative"), Call("lead", @"inner\relative"));
    }

    [Fact]
    public void APathOfWindowsIsFollowedFromTheDirectoryItIsGivenWith()
    {
        SkipUnlessWindows();
        string inner = Path.Combine(_directory, "inner"), other = Path.Combine(_directory, "other", "inner");
        foreach (string directory in (string[])[inner, other])
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "file.txt"), "content");
        }

        Assert.Equal((0, OfTheLibrary), Call("change", _directory));
        Assert.Equal((0, $"{OfTheLibrary}/inner/file.txt"), Call("follow", @"inner\file.txt"));
        Assert.Equal((0, ""), Call("start", Path.Combine(_directory, "other")));
        Assert.Equal((0, $"{OfTheLibrary}/other/inner/file.txt"), Call("follow", @"inner\file.txt"));
        Assert.Equal((0, $"{OfTheLibrary}/inner/file.txt"), Call("follow", @"..\inner\file.txt"));
        Assert.Equal((0, $"{OfTheLibrary}/inner/file.txt"), Call("follow", $@"{inner}\file.txt"));
    }

    [Fact]
    public void ADirectoryForARootMayBeWrittenToBeTakenAsItIs()
    {
        // (what begins the root of all drives begins this path too)
        SkipUnlessWindows();
        Directory.CreateDirectory(Path.Combine(_directory, "inner"));
        LinuxSyscallHost.Default = new LinuxSyscallHost { RootDirectory = @"\\?\" + _directory };
        Assert.Equal((0, "content"), Call("load", "/file.txt"));
        Assert.Equal((1, 1, 2), (Call("kind", "/").Result, Call("kind", "/inner").Result, Call("kind", "/file.txt").Result));
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("kind", "/none").Result);
        Assert.Equal((0, ". .. file.txt inner "), Call("list", "/"));
        Assert.Equal((0, ". .. "), Call("list", "/inner"));
        Assert.Equal((7, "content"), Call("replace", "/file.txt"));
    }

    [Fact]
    public void AFileTakesThePlaceOfOneThatIsOpen()
    {
        // (how a program writes a file anew: who has the old one open keeps that)
        Assert.Equal((7, "content"), Call("replace", Path.Combine(_directory, "file.txt")));
        Assert.Equal("anew", File.ReadAllText(Path.Combine(_directory, "file.txt")));
    }
}
