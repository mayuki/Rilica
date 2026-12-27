using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What a program asks of where a range of a file is kept: its place (<c>fallocate</c>), and that it is written there (<c>sync_file_range</c>).</summary>
public abstract class FileRangeTests(AddressModel model) : IDisposable
{
    private const string Calls =
        """
        enum { EBADF = 9, EINVAL = 22, EFBIG = 27, ESPIPE = 29, EOPNOTSUPP = 95 };
        static long allocate(long fd, long mode, long offset, long length) { return CALL(47, fd, mode, offset, length, 0); }
        static long write_back(long fd, long offset, long length, long flags) { return CALL(84, fd, offset, length, flags, 0); }
        static long seek(long fd, long offset, long whence) { return CALL(62, fd, offset, whence, 0, 0); }
        static long size_of(long fd) { long at = seek(fd, 0, 1), size = seek(fd, 0, 2); seek(fd, at, 0); return size; }

        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-ranges-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private LinuxProgram Build(string source)
    {
        var program = LinuxProgram.BuildFreestanding(Calls + source, model);
        program.Host.RootDirectory = _directory;
        return program;
    }

    [Fact]
    public void AFileIsMadeAsLongAsTheRangeThatItIsToHaveRoomFor()
    {
        using var program = Build(
            """
            long check(void)
            {
                char found[8];
                long fd = open_at("file", 0102), reading = open_at("file", 0);
                if (write_to(fd, "text") != 4 || allocate(fd, 0, 0, 100) || size_of(fd) != 100 || size_of(reading) != 100) return 1;

                // What is there stays, with the place in the file, and a file that is longer is as it was
                if (seek(fd, 0, 1) != 4 || allocate(fd, 0, 10, 20) || size_of(fd) != 100 || allocate(fd, 0, 99, 2) || size_of(fd) != 101) return 2;
                if (read_from(reading, found, 8) != 8 || found[0] != 't' || found[3] != 't' || found[4] || found[7]) return 3;

                if (allocate(fd, 0, -1, 10) != -EINVAL || allocate(fd, 0, 0, 0) != -EINVAL || allocate(fd, 0, 0, -1) != -EINVAL) return 4;
                if (allocate(fd, 0, 0x7ffffffffffffff0, 0x100) != -EFBIG || allocate(fd, 0x4000, 0, 1) != -EOPNOTSUPP) return 5;
                if (allocate(reading, 0, 0, 200) != -EBADF || allocate(open_at("/", 0), 0, 0, 200) != -EBADF || allocate(77, 0, 0, 200) != -EBADF) return 6;
                int ends[2];
                if (CALL(59, ends, 0, 0, 0, 0) || allocate(ends[0], 0, 0, 200) != -EBADF || allocate(ends[1], 0, 0, 200) != -ESPIPE) return 7;
                return size_of(fd) == 101 ? 0 : 8;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(101, new FileInfo(Path.Combine(_directory, "file")).Length);
        Assert.Empty(program.Logged);
    }

    [Fact]
    public void ARangeIsWrittenBack()
    {
        using var program = Build(
            """
            long check(void)
            {
                long fd = open_at("file", 0102);
                if (write_to(fd, "text") != 4 || write_back(fd, 0, 4, 2) || write_back(fd, 0, 0, 7) || write_back(fd, 100, 100, 0)) return 1;
                if (write_back(fd, 0, 4, 8) != -EINVAL || write_back(fd, -1, 4, 2) != -EINVAL || write_back(fd, 0, -1, 2) != -EINVAL) return 2;
                if (write_back(fd, 0x7fffffffffffffff, 1, 2) != -EINVAL || write_back(77, 0, 4, 2) != -EBADF) return 3;

                // Of a file that was opened to be read too, and of what is no file not at all
                long ends[2];
                if (write_back(open_at("file", 0), 0, 4, 7) || CALL(59, ends, 0, 0, 0, 0)) return 4;
                int *pipe = (int *)ends;
                return write_back(pipe[1], 0, 4, 2) != -ESPIPE || allocate(pipe[1], 0, 0, 4) != -ESPIPE;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Empty(program.Logged);
    }
}

public sealed class IsolatedFileRangeTests() : FileRangeTests(AddressModel.Isolated);

public sealed class HostAddressFileRangeTests() : FileRangeTests(AddressModel.Host);
