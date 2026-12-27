namespace Rilica.Runtime.Tests;

/// <summary>The size of the stack for what was machine code (<see cref="MachineStack.Size"/>), as a setting of the process has it.</summary>
public class MachineStackTests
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
}
