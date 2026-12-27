namespace Rilica.AArch64;

/// <summary>
/// An instruction of A64: its word, which encoding that is, and the encoding's fields, each by Arm's name for it
/// (<c>Rd</c>, <c>imm12</c>).
/// </summary>
/// <remarks>
/// Any word can be asked for: one that is no instruction has the encoding <see cref="A64Encoding.None"/>. A field that
/// the encoding does not have is a mistake of whoever asks, and throws.
/// </remarks>
public readonly partial struct A64Instruction(uint word)
{
    /// <summary>The size of every instruction, in bytes.</summary>
    public const int Size = 4;

    public uint Word { get; } = word;

    public A64Encoding Encoding { get; } = A64Table.Find(word);

    /// <summary>
    /// The instruction's name in assembly, not that of an alias: <c>subs</c>, never <c>cmp</c>. (What an operand adds to a
    /// name is not in it: the condition of <c>b.eq</c>, the 2 of <c>saddl2</c>.)
    /// </summary>
    public string Mnemonic => A64Table.MnemonicOf(Encoding);

    /// <summary>What a processor has to have for it. (A word that is no instruction is none on any.)</summary>
    public A64Requirement Requirement => A64Table.RequirementOf(Encoding, Word);

    public override string ToString() => $"{Mnemonic} ({Encoding}, 0x{Word:X8})";

    private uint Field(A64Field field)
    {
        var (start, width) = A64Table.PlaceOf(Encoding, field);
        return (Word >> start) & ((1u << width) - 1);
    }
}
