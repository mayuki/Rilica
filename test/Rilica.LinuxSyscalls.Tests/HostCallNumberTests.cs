using System.Reflection;
using System.Text.RegularExpressions;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// What musl asks the host and is no system call has a number below those of all system calls. Both sides write it down, and two
/// changes that are made at the same time can take the same one without a conflict of Git's.
/// </summary>
public sealed partial class HostCallNumberTests
{
    [GeneratedRegex(@"^#define (RILICA_\w+) \(-0x7fffffffffffffffL(?: (?<sign>[+-]) (?<distance>\d+))?\)", RegexOptions.Multiline)]
    private static partial Regex Definition { get; }

    [Fact]
    public void AreEachForOneThingAndTheSameOnBothSides()
    {
        using var reader = new StreamReader(typeof(HostCallNumberTests).Assembly.GetManifestResourceStream("syscall_arch.h")!);
        (string Name, long Number)[] inMusl = [.. Definition.Matches(reader.ReadToEnd().ReplaceLineEndings("\n")).Select(static definition => (
            definition.Groups[1].Value,
            -long.MaxValue + (definition.Groups["sign"].Value == "-" ? -1 : 1) * (definition.Groups["distance"] is { Success: true } distance ? long.Parse(distance.Value) : 0)))];
        (string Name, long Number)[] inTheHost = [.. typeof(LinuxSyscallHost).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(static field => field is { IsLiteral: true } && field.FieldType == typeof(long))
            .Select(static field => (field.Name, (long)field.GetRawConstantValue()!))
            .Where(static constant => constant.Item2 < long.MinValue + 0x1000)];

        Assert.Contains(("RILICA_NOT_STARTED", long.MinValue), inMusl);
        Assert.Empty(SharedNumbers(inMusl));
        Assert.Empty(SharedNumbers(inTheHost));
        Assert.Equal(inMusl.Select(static call => call.Number).Order(), inTheHost.Select(static call => call.Number).Order());
    }

    private static IEnumerable<string> SharedNumbers((string Name, long Number)[] calls) =>
        calls.GroupBy(static call => call.Number, static call => call.Name).Where(static names => names.Count() > 1).Select(static names => string.Join(" and ", names));
}
