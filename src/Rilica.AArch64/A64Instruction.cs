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

    /// <summary>The group that the encoding is in: what it does is a matter of fields that all in the group have.</summary>
    public A64Group Group => A64Table.GroupOf(Encoding);

    /// <summary>What a processor has to have for it. (A word that is no instruction is none on any.)</summary>
    public A64Requirement Requirement => A64Table.RequirementOf(Encoding, Word);

    /// <summary>
    /// The distance in bytes that an instruction with one has: from itself to where it branches to or what it reads. That
    /// of <c>adrp</c> is between two pages of 4096 bytes.
    /// </summary>
    internal long Distance => Group switch
    {
        A64Group.branch_imm => Signed(imm26, 26) * Size,
        A64Group.condbranch or A64Group.compbranch or A64Group.loadlit => Signed(imm19, 19) * Size,
        A64Group.testbranch => Signed(imm14, 14) * Size,
        A64Group.pcreladdr => Signed((immhi << 2) | immlo, 21) * (op == 0 ? 1 : 4096),
        _ => throw new InvalidOperationException($"{Encoding} has no distance"),
    };

    /// <summary>A field of some bits as a number with a sign.</summary>
    internal static long Signed(uint field, int bits) => (long)((ulong)field << (64 - bits)) >> (64 - bits);

    public override string ToString() => $"{Mnemonic} ({Encoding}, 0x{Word:X8})";

    private uint Field(A64Field field)
    {
        var (start, width) = A64Table.PlaceOf(Encoding, field);
        return (Word >> start) & ((1u << width) - 1);
    }
}
