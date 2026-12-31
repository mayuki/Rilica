using System.Buffers.Binary;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>The settings of a terminal of macOS, as a program for Linux has them (<see cref="MacOSTerminals"/>).</summary>
public sealed class MacOSTerminalTests
{
    /// <summary>What macOS 27 gives a new terminal, as <c>tcgetattr</c> has it.</summary>
    private static unsafe MacOSTerminals.Settings NewTerminal()
    {
        var settings = new MacOSTerminals.Settings { Input = 0x2b02, Output = 3, Control = 0x4b00, Local = 0x5cb, InputSpeed = 9600, OutputSpeed = 9600 };
        ReadOnlySpan<byte> characters = [4, 255, 255, 127, 23, 21, 18, 255, 3, 28, 26, 25, 17, 19, 22, 15, 1, 0, 20, 255];
        characters.CopyTo(new Span<byte>(settings.Characters, characters.Length));
        return settings;
    }

    private static unsafe byte[] CharactersOf(MacOSTerminals.Settings settings) => new Span<byte>(settings.Characters, 20).ToArray();

    private static (uint Input, uint Output, uint Control, uint Local) FlagsOf(ReadOnlySpan<byte> settings) => (
        BinaryPrimitives.ReadUInt32LittleEndian(settings), BinaryPrimitives.ReadUInt32LittleEndian(settings[4..]),
        BinaryPrimitives.ReadUInt32LittleEndian(settings[8..]), BinaryPrimitives.ReadUInt32LittleEndian(settings[12..]));

    [Fact]
    public void AreThoseOfLinux()
    {
        byte[] found = new byte[MacOSTerminals.SizeOfLinuxSettings];
        found.AsSpan().Fill(0xcc);
        MacOSTerminals.ToLinux(NewTerminal(), found);

        // BRKINT ICRNL IXON IXANY IMAXBEL, OPOST ONLCR, B9600 CS8 CREAD HUPCL, ISIG ICANON ECHO ECHOE ECHOCTL ECHOKE IEXTEN
        Assert.Equal((0x2d02u, 5u, 0x4bdu, 0x8a1bu), FlagsOf(found));

        // (none is 0 there, and 255 here)
        Assert.Equal([0, 3, 28, 127, 21, 4, 0, 1, 0, 17, 19, 26, 0, 18, 15, 23, 22, 0, 0, 0], found[16..]);
    }

    [Fact]
    public void WhatLinuxHasNoWordForStaysAsItIs()
    {
        // CIGNORE, ONOEOT, ALTWERASE and NOKERNINFO, and a speed between those of Linux
        var before = NewTerminal();
        (before.Control, before.Output, before.Local, before.InputSpeed, before.OutputSpeed) = (before.Control | 1, before.Output | 8, before.Local | 0x2000200, 14400, 14400);
        byte[] settings = new byte[MacOSTerminals.SizeOfLinuxSettings];
        MacOSTerminals.ToLinux(in before, settings);

        var after = before;
        MacOSTerminals.FromLinux(settings, ref after);
        Assert.Equal((before.Input, before.Output, before.Control, before.Local), (after.Input, after.Output, after.Control, after.Local));
        Assert.Equal((14400ul, 14400ul), (after.InputSpeed, after.OutputSpeed));
        Assert.Equal(CharactersOf(before), CharactersOf(after));
    }

    /// <summary>Of the two flags that Linux has one for, a terminal may have either (CCTS_OFLOW, CRTS_IFLOW).</summary>
    [Theory]
    [InlineData(0x10000)]
    [InlineData(0x20000)]
    [InlineData(0x30000)]
    public void AFlagStaysAsItIsUnlessTheProgramWantsAnother(ulong flags)
    {
        const uint Both = 0x80000000;
        var settings = NewTerminal();
        settings.Control |= flags;
        byte[] wanted = new byte[MacOSTerminals.SizeOfLinuxSettings];
        MacOSTerminals.ToLinux(in settings, wanted);
        MacOSTerminals.FromLinux(wanted, ref settings);
        Assert.Equal(0x4b00 | flags, settings.Control);

        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(8), FlagsOf(wanted).Control ^ Both);
        MacOSTerminals.FromLinux(wanted, ref settings);
        Assert.Equal(flags == 0x30000 ? 0x4b00ul : 0x34b00ul, settings.Control);
    }

    /// <summary>A line may bring less in a second than it takes. Linux has the other speed 16 bits further, and 0 there for the same.</summary>
    [Fact]
    public void HasASpeedForEachWay()
    {
        var settings = NewTerminal();
        byte[] wanted = new byte[MacOSTerminals.SizeOfLinuxSettings], found = new byte[MacOSTerminals.SizeOfLinuxSettings];
        MacOSTerminals.ToLinux(in settings, wanted);
        const uint B1200 = 9, B115200 = 0x1002, Speeds = 0x100f;
        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(8), FlagsOf(wanted).Control & ~Speeds | B115200 | B1200 << 16);
        MacOSTerminals.FromLinux(wanted, ref settings);
        Assert.Equal((1200ul, 115200ul), (settings.InputSpeed, settings.OutputSpeed));
        MacOSTerminals.ToLinux(in settings, found);
        Assert.Equal(wanted, found);

        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(8), FlagsOf(wanted).Control & ~(Speeds << 16));
        MacOSTerminals.FromLinux(wanted, ref settings);
        Assert.Equal((115200ul, 115200ul), (settings.InputSpeed, settings.OutputSpeed));
    }

    [Fact]
    public void AreChangedToWhatAProgramWants()
    {
        // What cfmakeraw of the C library makes of them, for a key at a time and with a limit of 0.3 s; and Ctrl+C is Ctrl+G
        var settings = NewTerminal();
        byte[] wanted = new byte[MacOSTerminals.SizeOfLinuxSettings];
        MacOSTerminals.ToLinux(in settings, wanted);
        var (input, output, control, local) = FlagsOf(wanted);
        BinaryPrimitives.WriteUInt32LittleEndian(wanted, input & ~0x5ebu);
        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(4), output & ~1u);
        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(8), control & ~0x130u | 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(12), local & ~0x804bu);
        (wanted[17], wanted[17 + 5], wanted[17 + 6]) = (7, 3, 0);

        MacOSTerminals.FromLinux(wanted, ref settings);

        // IXANY IMAXBEL, ONLCR, CS8 CREAD HUPCL, ECHOE ECHOCTL ECHOKE
        Assert.Equal((0x2800ul, 2ul, 0x4b00ul, 0x43ul), (settings.Input, settings.Output, settings.Control, settings.Local));
        Assert.Equal([4, 255, 255, 127, 23, 21, 18, 255, 7, 28, 26, 25, 17, 19, 22, 15, 0, 3, 20, 255], CharactersOf(settings));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0xf, 38400)]
    [InlineData(0x1001, 57600)]
    [InlineData(0x1002, 115200)]
    [InlineData(0x100f, 4000000)]
    public void HasTheSpeedsOfLinux(uint number, int speed)
    {
        var settings = NewTerminal();
        byte[] wanted = new byte[MacOSTerminals.SizeOfLinuxSettings], found = new byte[MacOSTerminals.SizeOfLinuxSettings];
        MacOSTerminals.ToLinux(in settings, wanted);
        BinaryPrimitives.WriteUInt32LittleEndian(wanted.AsSpan(8), FlagsOf(wanted).Control & ~0x100fu | number);
        MacOSTerminals.FromLinux(wanted, ref settings);
        Assert.Equal(((ulong)speed, (ulong)speed), (settings.InputSpeed, settings.OutputSpeed));

        MacOSTerminals.ToLinux(in settings, found);
        Assert.Equal(wanted, found);
    }
}
