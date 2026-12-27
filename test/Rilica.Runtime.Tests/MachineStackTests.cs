using System.Globalization;
using System.Runtime.InteropServices;

namespace Rilica.Runtime.Tests;

/// <summary>The stack for what was machine code: its size (<see cref="MachineStack.Size"/>), as a setting of the process has it, and what is around it.</summary>
public partial class MachineStackTests
{
    private const int Otherwise = 1 << 23;

    [Theory]
    [InlineData(null, Otherwise)]
    [InlineData("65536", 65536)]
    [InlineData("1048576", 1 << 20)]
    [InlineData(4 << 20, 4 << 20)]
    [InlineData(4L << 20, 4 << 20)]
    [InlineData("1", 65536)]        // (whole pages of any platform)
    [InlineData("65537", 131072)]
    [InlineData("1073741824", 1 << 30)]
    public void ASettingSaysHowMuchAThreadHas(object? setting, int size) => Assert.Equal(size, MachineStack.SizeOf(setting, Otherwise));

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-65536")]
    [InlineData("1M")]
    [InlineData("1,048,576")]
    [InlineData("1073741825")]
    [InlineData("99999999999")]
    public void WhatIsNoSizeIsRefused(object setting) =>
        Assert.Contains(MachineStack.SettingName, Assert.Throws<InvalidOperationException>(() => MachineStack.SizeOf(setting, Otherwise)).Message);

    /// <summary>
    /// A function takes all that it needs in one step, and may store at the lower end of it first: that is to be no memory of
    /// anything else, though the function takes many times what there is.
    /// </summary>
    [Fact]
    public void FarBelowIsNothingElse()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "The system's own answer is read on Windows and Linux only.");
        nint lowest = (nint)MachineStack.Enter() - MachineStack.Size;
        Assert.True(FreeOfUseBelow(lowest) >= 64 << 20, $"{FreeOfUseBelow(lowest)} bytes");
    }

    /// <summary>How many bytes right below an address are reserved, and may not be accessed.</summary>
    private static long FreeOfUseBelow(nint address)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint Reserved = 0x2000;
            Assert.NotEqual(0, VirtualQuery(address - 1, out var region, Marshal.SizeOf<Region>()));
            Assert.Equal(Reserved, region.State);
            return address - region.AllocationBase;
        }

        // (from-to rwxp ...)
        string line = Assert.Single(File.ReadLines("/proc/self/maps"), line => line.Split('-', ' ')[1] == address.ToString("x", CultureInfo.InvariantCulture));
        Assert.Equal("---p", line.Split(' ')[1]);
        return address - nint.Parse(line.Split('-')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Region
    {
        public nint Base, AllocationBase;
        public uint AllocationProtection;
        public nint Size;
        public uint State, Protection, Kind;
    }

    [LibraryImport("kernel32")]
    private static partial nint VirtualQuery(nint address, out Region region, nint size);
}
