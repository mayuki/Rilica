using System.Runtime.InteropServices;
using System.Text;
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

            // (as a library writes it that takes a path without a slash at its beginning for one from its directory)
            $@"/C:/Windows/{_directory}\file.txt",
        ];
        Assert.All(paths, path => Assert.Equal((0, "content"), Call("load", path)));

        Assert.Equal((0, OfTheLibrary), Call("change", _directory));
        Assert.Equal((0, "content"), Call("load", "file.txt"));
        Assert.Equal((0, "content"), Call("load", @"..\" + Path.GetFileName(_directory) + @"\file.txt"));
        Assert.Equal((0, $"{OfTheLibrary}/file.txt"), Call("resolve", "file.txt"));
        Assert.Equal((0, $"{OfTheLibrary}/file.txt"), Call("resolve", $@"{_directory}\file.txt"));
    }

    [Fact]
    public void WhatIsNoPathIsRefused()
    {
        SkipUnlessWindows();
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("load", "/etc/passwd").Result);
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("save", "/file.txt").Result);
        Assert.Equal(-(int)LinuxErrno.NoEntry, Call("load", $@"{_directory}\none.txt").Result);
        Assert.Equal(-(int)LinuxErrno.NotDirectory, Call("load", $@"{_directory}\file.txt\none").Result);

        // (a stream of the file, and a path from the directory that the process has on a drive)
        Assert.Equal(-(int)LinuxErrno.Invalid, Call("save", $@"{_directory}\file.txt:stream").Result);
        Assert.Equal(-(int)LinuxErrno.Invalid, Call("save", "C:file.txt").Result);
        Assert.Equal(["file.txt"], Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public void TheRootHoldsTheDrives()
    {
        SkipUnlessWindows();
        var (result, names) = Call("list", "/");
        Assert.Equal(0, result);
        Assert.Contains($"{_directory[..2]} ", names);
        Assert.Contains("tmp ", names);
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
