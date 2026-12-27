using System.Runtime.InteropServices;

namespace Rilica.Runtime.Tests;

/// <summary>A console of Windows that takes escape sequences while a program writes some, and is as it was after that.</summary>
public sealed partial class ConsoleEscapesTests
{
    private const uint Processed = 1, Wrapped = 2, Terminal = 4, Usual = Processed | Wrapped;
    private const nint Output = 7, Error = 11;

    /// <summary>The modes of the consoles that there are.</summary>
    private readonly Dictionary<nint, uint> _modes = new() { [Output] = Usual, [Error] = Usual };

    private int _asked;
    private bool _isOld;

    private ConsoleEscapes Escapes() => new(
        console =>
        {
            _asked++;
            return _modes.TryGetValue(console, out uint mode) ? mode : null;
        },
        (console, mode) =>
        {
            if (_isOld && (mode & Terminal) != 0)
            {
                return false;
            }

            _modes[console] = mode;
            return true;
        });

    [Fact]
    public void AreTakenFromTheFirstOneOn()
    {
        var escapes = Escapes();
        escapes.Prepare(Output, "text\r\n");
        Assert.Equal((Usual, 0), (_modes[Output], _asked));

        escapes.Prepare(Output, "a \u001b[1mbold");
        Assert.Equal(Usual | Terminal, _modes[Output]);
        Assert.Equal(Usual, _modes[Error]);

        escapes.PutBack();
        Assert.Equal(Usual, _modes[Output]);
    }

    [Fact]
    public void NeedTheControlCharactersToo()
    {
        _modes[Output] = 0;
        var escapes = Escapes();
        escapes.Prepare(Output, "\u001b[1m");
        Assert.Equal(Processed | Terminal, _modes[Output]);

        escapes.PutBack();
        Assert.Equal(0u, _modes[Output]);
    }

    [Fact]
    public void AreLeftOnWhereTheyWere()
    {
        _modes[Output] = Usual | Terminal;
        var escapes = Escapes();
        escapes.Prepare(Output, "\u001b[1m");
        escapes.PutBack();
        Assert.Equal(Usual | Terminal, _modes[Output]);
    }

    [Fact]
    public void AreTakenAgainWhereAnotherProgramHasEnded()
    {
        // (it had them taken before this one looked, and has put the console back)
        _modes[Output] = Usual | Terminal;
        var escapes = Escapes();
        escapes.Prepare(Output, "\u001b[1m");
        for (int i = 0; i < 2; i++)
        {
            _modes[Output] = Usual;
            escapes.Prepare(Output, "\u001b[1m");
            Assert.Equal(Usual | Terminal, _modes[Output]);
        }

        escapes.PutBack();
        Assert.Equal(Usual, _modes[Output]);
    }

    [Fact]
    public void LeaveWhatAnotherProgramHasChanged()
    {
        var escapes = Escapes();
        escapes.Prepare(Output, "\u001b[1m");
        _modes[Output] &= ~Wrapped;
        escapes.PutBack();
        Assert.Equal(Processed, _modes[Output]);
    }

    [Fact]
    public void AreOverWithTheProgram()
    {
        // (another thread of it may still write)
        var escapes = Escapes();
        escapes.Prepare(Output, "\u001b[1m");
        escapes.Prepare(Error, "\u001b[1m");
        escapes.PutBack();
        escapes.Prepare(Output, "\u001b[1m");
        Assert.Equal((Usual, Usual), (_modes[Output], _modes[Error]));
    }

    [Fact]
    public void AreNoErrorWhereTheConsoleHasNone()
    {
        _isOld = true;
        var escapes = Escapes();
        escapes.Prepare(Output, "\u001b[1m");
        escapes.Prepare(13, "\u001b[1m");
        escapes.PutBack();
        Assert.Equal(Usual, _modes[Output]);
        Assert.Equal(2, _modes.Count);
    }

    [Fact]
    public unsafe void AreColorsInARealConsole()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has such consoles.");
        const uint ReadAndWrite = 0xc0000000, OfText = 1;
        nint buffer = CreateConsoleScreenBuffer(ReadAndWrite, 0, 0, OfText, 0);
        Assert.SkipWhen(buffer == -1, "The tests run without a console.");
        try
        {
            Assert.True(GetConsoleMode(buffer, out uint before));
            var escapes = StandardStreams.MakeEscapes();
            using var stream = StandardStreams.OpenConsoleOutput(buffer, escapes);
            stream.Write("a\u001b[31mb\u001b[0mc"u8);
            escapes.PutBack();
            stream.Write("d"u8);

            char* text = stackalloc char[4];
            ushort* colors = stackalloc ushort[4];
            Assert.True(ReadConsoleOutputCharacterW(buffer, text, 4, 0, out int count) && count == 4);
            Assert.Equal("abcd", new string(text, 0, 4));
            Assert.True(ReadConsoleOutputAttribute(buffer, colors, 4, 0, out count) && count == 4);
            const int Foreground = 0xf, Red = 4;
            Assert.Equal(Red, colors[1] & Foreground);
            Assert.NotEqual(Red, colors[2] & Foreground);
            Assert.True(GetConsoleMode(buffer, out uint after));
            Assert.Equal(before, after);
        }
        finally
        {
            CloseHandle(buffer);
        }
    }

    [LibraryImport("kernel32")]
    private static partial nint CreateConsoleScreenBuffer(uint access, uint share, nint security, uint flags, nint data);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReadConsoleOutputCharacterW(nint console, char* text, int length, uint from, out int count);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReadConsoleOutputAttribute(nint console, ushort* colors, int length, uint from, out int count);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint console, out uint mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
