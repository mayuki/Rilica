namespace Rilica.AArch64;

/// <summary>Thrown when an ELF object is damaged, or is not one of AArch64 that is still to be linked.</summary>
public sealed class ElfException(string message) : Exception(message);

/// <summary>What an ELF file is for, as its first bytes say.</summary>
/// <param name="Is64Bit">True for the format of 64 bits.</param>
/// <param name="IsLittleEndian">True when the lowest byte of a number comes first.</param>
/// <param name="Kind">Whether it is an object, a program or a shared library.</param>
/// <param name="Machine">The number of its processor.</param>
public readonly record struct ElfIdentity(bool Is64Bit, bool IsLittleEndian, ElfKind Kind, int Machine)
{
    internal const int MachineAArch64 = 183;

    /// <summary>True for what <see cref="ElfObject"/> reads: an object of AArch64 with addresses of 64 bits.</summary>
    public bool IsAArch64Object => Is64Bit && IsLittleEndian && Kind == ElfKind.Relocatable && Machine == MachineAArch64;

    /// <summary>What the file is, for a message: "an object for x86-64".</summary>
    public override string ToString()
    {
        string kind = Kind switch
        {
            ElfKind.Relocatable => "an object",
            ElfKind.Executable => "a program",
            ElfKind.Shared => "a shared library or a program",
            _ => "an ELF file",
        };
        string machine = Machine switch
        {
            3 => "x86",
            40 => "Arm (32 bits)",
            62 => "x86-64",
            MachineAArch64 => (Is64Bit, IsLittleEndian) switch
            {
                (true, true) => "AArch64",
                (false, _) => "AArch64 with addresses of 32 bits",
                (_, false) => "AArch64 with the highest byte first",
            },
            243 => "RISC-V",
            _ => $"the machine with ELF's number {Machine}",
        };
        return $"{kind} for {machine}";
    }
}

/// <summary>The kinds of ELF file (<c>ET_*</c>).</summary>
public enum ElfKind : ushort
{
    Relocatable = 1,
    Executable = 2,
    Shared = 3,
}

/// <summary>The kinds of section (<c>SHT_*</c>) that are told apart; others are there with their numbers.</summary>
public enum ElfSectionType : uint
{
    Null = 0,
    ProgBits = 1,
    SymbolTable = 2,
    StringTable = 3,
    RelocationsWithAddends = 4,
    Note = 7,
    NoBits = 8,
    Relocations = 9,
    InitArray = 14,
    FiniArray = 15,
    PreinitArray = 16,
    Group = 17,
    SymbolSectionIndices = 18,
    CompactRelocations = 0x40000014,
}

/// <summary>The properties of a section (<c>SHF_*</c>).</summary>
[Flags]
public enum ElfSectionFlags : ulong
{
    None = 0,
    Write = 1,
    Allocate = 2,
    Execute = 4,
    Merge = 0x10,
    Strings = 0x20,
    LinkOrder = 0x80,
    Group = 0x200,
    ThreadLocal = 0x400,
}

public enum ElfBinding : byte
{
    Local = 0,
    Global = 1,
    Weak = 2,
}

public enum ElfSymbolType : byte
{
    None = 0,
    Object = 1,
    Function = 2,
    Section = 3,
    File = 4,
    Common = 5,
    ThreadLocal = 6,
    IndirectFunction = 10,
}

public enum ElfVisibility : byte
{
    Default = 0,
    Internal = 1,
    Hidden = 2,
    Protected = 3,
}

/// <summary>Where the value of a symbol is.</summary>
public enum ElfSymbolPlace : byte
{
    /// <summary>In another object.</summary>
    Undefined,

    /// <summary>In a section of this one: the value is the distance from the section's start.</summary>
    Section,

    /// <summary>Nowhere: the value is a number.</summary>
    Absolute,

    /// <summary>In memory that the linker sets aside: the value is the alignment.</summary>
    Common,
}

/// <summary>
/// The relocations of AArch64 (<c>R_AARCH64_*</c>, by the names of the ELF supplement for the architecture) that objects
/// of assembly are known to have. Others are there with their numbers.
/// </summary>
public enum ElfRelocationType : uint
{
    NONE = 0,

    ABS64 = 257,
    ABS32 = 258,
    ABS16 = 259,
    PREL64 = 260,
    PREL32 = 261,
    PREL16 = 262,

    MOVW_UABS_G0 = 263,
    MOVW_UABS_G0_NC = 264,
    MOVW_UABS_G1 = 265,
    MOVW_UABS_G1_NC = 266,
    MOVW_UABS_G2 = 267,
    MOVW_UABS_G2_NC = 268,
    MOVW_UABS_G3 = 269,

    LD_PREL_LO19 = 273,
    ADR_PREL_LO21 = 274,
    ADR_PREL_PG_HI21 = 275,
    ADR_PREL_PG_HI21_NC = 276,
    ADD_ABS_LO12_NC = 277,
    LDST8_ABS_LO12_NC = 278,

    TSTBR14 = 279,
    CONDBR19 = 280,
    JUMP26 = 282,
    CALL26 = 283,

    LDST16_ABS_LO12_NC = 284,
    LDST32_ABS_LO12_NC = 285,
    LDST64_ABS_LO12_NC = 286,
    LDST128_ABS_LO12_NC = 299,

    ADR_GOT_PAGE = 311,
    LD64_GOT_LO12_NC = 312,

    PLT32 = 314,
}
