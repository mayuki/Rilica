using System.Globalization;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.AArch64.Tests.Instructions;

/// <summary>Instructions do in a program that Rilica makes what they do on a processor.</summary>
public sealed class InstructionTests
{
    private static readonly Dictionary<string, InstructionGroup> s_groups = new()
    {
        ["integers"] = new InstructionGroup(IntegerInstructions.All, Needs: ["crc32"]),
        ["calls"] = new InstructionGroup(CallInstructions.All, CallInstructions.Assembly, CallInstructions.C),
        ["vectors"] = new InstructionGroup(VectorInstructions.All, HasVectors: true),
        ["vector-arithmetic"] = new InstructionGroup(VectorArithmeticInstructions.All, HasVectors: true, Needs: ["asimdrdm", "asimddp", "i8mm"]),
        ["ciphers"] = new InstructionGroup(CipherInstructions.All, HasVectors: true, Needs: ["aes", "pmull", "sha1", "sha2"]),
        ["floating-point"] = new InstructionGroup(
            FloatingPointInstructions.All, HasVectors: true, Needs: ["fphp", "asimdhp"], Points: FloatingPointInstructions.Points),
        ["atomics"] = new InstructionGroup(AtomicInstructions.All, Needs: ["atomics"]),
    };

    public static TheoryData<string> Groups() => [.. s_groups.Keys];

    public static TheoryData<string, AddressModel> GroupsAndModels()
    {
        var data = new TheoryData<string, AddressModel>();
        foreach (string group in s_groups.Keys)
        {
            data.Add(group, AddressModel.Isolated);
            data.Add(group, AddressModel.Host);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(GroupsAndModels))]
    public void DoWhatTheyDoOnAProcessor(string group, AddressModel model)
    {
        var pieces = s_groups[group].Pieces;
        using var program = CompiledProgram.Build(InstructionProgram.Modules(s_groups[group]), new CompiledProgram.Options
        {
            Link = options =>
            {
                options.AddressModel = model;
                options.MachineCode = new MachineCodeBinder();
            },
        });
        string[] expected = Recorded(group), actual = Record(pieces, [.. pieces.Select((_, i) => (ulong)program.Call<long>("run", i))]);

        Assert.Equal(expected.Length, actual.Length);
        string[] differing = [.. expected.Except(actual)];
        Assert.True(differing.Length == 0, $"{differing.Length} of {expected.Length} do something else:\n{string.Join('\n', differing)}");
    }

    /// <summary>
    /// A record is what a processor says today. (Where it is not, for the pieces have changed, the lines that are expected
    /// here are the new record, which is also written where <c>RILICA_RECORD</c> names a directory.)
    /// </summary>
    [Theory]
    [MemberData(nameof(Groups))]
    public void WhatIsRecordedIsWhatAProcessorDoes(string group)
    {
        Assert.SkipUnless(InstructionProgram.CanRunNatively, "Nothing here runs programs for AArch64 (qemu-aarch64-static and aarch64-linux-gnu-gcc, or such a host with clang).");
        Assert.SkipUnless(InstructionProgram.HasInstructionsOf(s_groups[group]), $"The processor lacks instructions that are recorded ({string.Join(' ', s_groups[group].Needs ?? [])}).");
        var pieces = s_groups[group].Pieces;
        string[] record = Record(pieces, InstructionProgram.RunNatively(s_groups[group]));
        if (Environment.GetEnvironmentVariable("RILICA_RECORD") is { Length: > 0 } directory)
        {
            File.WriteAllLines(Path.Combine(directory, group + ".expected"), record);
        }

        Assert.Equal(record, Recorded(group));
    }

    private static string[] Record(IReadOnlyList<string> pieces, ulong[] results) =>
        [.. pieces.Zip(results, static (piece, result) => $"{result.ToString("x16", CultureInfo.InvariantCulture)} {piece}")];

    private static string[] Recorded(string group) => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Instructions", group + ".expected"));
}
