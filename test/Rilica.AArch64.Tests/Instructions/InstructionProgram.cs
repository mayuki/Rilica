using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.AArch64.Tests.Instructions;

/// <summary>Pieces of assembly, and what they call: functions of assembly and of C.</summary>
/// <param name="Needs">What a processor is to have for them that not every one of today has, by Linux's names (<c>/proc/cpuinfo</c>).</param>
/// <param name="Points">What the vectors are filled with where that is floating point, for each piece.</param>
internal sealed record InstructionGroup(
    IReadOnlyList<string> Pieces, string Assembly = "", string C = "", bool HasVectors = false, IReadOnlyList<string>? Needs = null, IReadOnlyList<PointsOfPiece>? Points = null);

/// <summary>The numbers of floating point that a piece takes and gives.</summary>
/// <param name="From">The size in bytes of those that it takes.</param>
/// <param name="To">
/// The size of those that it gives, where one that is none (NaN) counts as any other such: which one it is, processors do not
/// agree on. 0 where all bits count.
/// </param>
/// <param name="IsQuiet">Whether it is given none of those that signal an error, by which the result would be another one here.</param>
internal readonly record struct PointsOfPiece(int From, int To, bool IsQuiet = false);

/// <summary>
/// A program that runs pieces of assembly, mostly of one instruction, on many values: a function of assembly around each,
/// which takes the registers and the flags from a structure and puts them back, and C that fills the structure and makes
/// one number of all that comes out. It is built for a processor of AArch64 and by Rilica, and says the same if every
/// instruction does.
/// </summary>
/// <remarks>
/// A piece finds values in <c>x0</c> to <c>x7</c> and in the flags, and the address of the middle of 128 bytes of memory in
/// <c>x8</c>. All of these are compared afterwards. It may also write <c>x9</c> to <c>x15</c>, and keeps the rest. In a group
/// with vectors the same goes for <c>v0</c> to <c>v7</c>, and for <c>v16</c> to <c>v31</c>, which it may write.
/// </remarks>
internal static class InstructionProgram
{
    /// <summary>The features of the processor that is presented, for the assembler.</summary>
    private static readonly string[] s_assemblerOptions = ["-march=armv8.2-a+crc+lse+dotprod+i8mm+crypto+fp16"];

    /// <summary>The functions of assembly around the pieces.</summary>
    /// <param name="prefix">What a name of C begins with in assembly: <c>_</c> on macOS.</param>
    private static string AssemblyOf(InstructionGroup group, string prefix = "")
    {
        var text = new StringBuilder("    .text\n").Append(group.Assembly);
        var pieces = group.Pieces;
        for (int i = 0; i < pieces.Count; i++)
        {
            text.Append(
                $"""
                    .p2align 2
                    .globl {prefix}test_{i}
                {prefix}test_{i}:
                    mov x17, x0
                    ldr x8, [x17, #64]
                    msr nzcv, x8
                    add x8, x17, #144
                    ldp x0, x1, [x17]
                    ldp x2, x3, [x17, #16]
                    ldp x4, x5, [x17, #32]
                    ldp x6, x7, [x17, #48]

                """);
            if (group.HasVectors)
            {
                AppendVectors("ldp");
            }

            foreach (string statement in pieces[i].Split(';', StringSplitOptions.TrimEntries))
            {
                text.Append(statement.EndsWith(':') ? "" : "    ").Append(statement).Append('\n');
            }

            text.Append(
                """
                    stp x0, x1, [x17]
                    stp x2, x3, [x17, #16]
                    stp x4, x5, [x17, #32]
                    stp x6, x7, [x17, #48]
                    mrs x9, nzcv
                    sub x8, x8, x17
                    stp x9, x8, [x17, #64]

                """);
            if (group.HasVectors)
            {
                AppendVectors("stp");
            }

            text.Append("    ret\n");
        }

        return text.ToString();

        void AppendVectors(string name)
        {
            for (int i = 0; i < 8; i += 2)
            {
                text.Append($"    {name} q{i}, q{i + 1}, [x17, #{208 + (i * 16)}]\n");
            }
        }
    }

    /// <summary>
    /// The C: <c>run(i)</c> gives the number of what the piece <c>i</c> leaves. The first runs have each pair of some values
    /// that are special in <c>x1</c> and <c>x2</c>.
    /// </summary>
    private static string DriverOf(InstructionGroup group)
    {
        var numbers = Enumerable.Range(0, group.Pieces.Count);
        return $$"""
            typedef unsigned long long u64;
            {{group.C}}
            struct state { u64 x[8]; u64 flags, end; unsigned char memory[128]; {{(group.HasVectors ? "unsigned char v[8][16]; " : "")}}};
            {{string.Join('\n', numbers.Select(static i => $"void test_{i}(struct state *);"))}}
            static void (*const tests[])(struct state *) = { {{string.Join(", ", numbers.Select(static i => $"test_{i}"))}} };
            static const u64 special[] = {
                0, 1, 2, 3, 31, 32, 63, 64, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x7fffffff, 0x80000000, 0xffffffff,
                0x100000000, 0x7fffffffffffffff, 0x8000000000000000, 0xffffffff80000000, 0xfffffffffffffffe, 0xffffffffffffffff,
            };
            enum { SPECIAL = sizeof special / sizeof *special, RUNS = SPECIAL * SPECIAL + 500 };
            static u64 seed;
            static u64 next(void) {
                u64 z = seed += 0x9e3779b97f4a7c15;
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9;
                z = (z ^ (z >> 27)) * 0x94d049bb133111eb;
                return z ^ (z >> 31);
            }
            static u64 any(void) {
                u64 value = next();
                switch (next() % 4) {
                    case 0: return special[value % SPECIAL];
                    case 1: return value >> (next() % 64);
                    default: return value;
                }
            }
            {{(group.Points is { } points ? PointsInDriver(points) : group.HasVectors ? VectorsInDriver : "")}}
            u64 run(int i) {
                struct state state;
                u64 result = 0xcbf29ce484222325;
                seed = i;
                for (int n = 0; n < RUNS; n++) {
                    for (int r = 0; r < 8; r++) state.x[r] = any();
                    if (n < SPECIAL * SPECIAL) { state.x[1] = special[n % SPECIAL]; state.x[2] = special[n / SPECIAL]; }
                    state.flags = next() & 0xf0000000;
                    for (int b = 0; b < 128; b++) state.memory[b] = (unsigned char)next();
                    {{(group.Points is not null ? "for (int r = 0; r < 8; r++) fill(state.v[r], &pieces[i]);" : group.HasVectors ? "for (int r = 0; r < 8; r++) fill(state.v[r]);" : "")}}
                    tests[i](&state);
                    {{(group.Points is not null ? "for (int r = 0; r < 8; r++) join(state.v[r], pieces[i].to); for (int b = 0; b < 128; b += 16) join(&state.memory[b], pieces[i].to);" : "")}}
                    for (int r = 0; r < 8; r++) { result = (result ^ state.x[r]) * 0x100000001b3; result ^= result >> 29; }
                    result = ((result ^ state.flags) * 0x100000001b3 ^ state.end) * 0x100000001b3;
                    for (int b = 0; b < 128; b++) { result = (result ^ state.memory[b]) * 0x100000001b3; result ^= result >> 31; }
                    {{(group.HasVectors ? "for (int b = 0; b < 128; b++) { result = (result ^ state.v[b / 16][b % 16]) * 0x100000001b3; result ^= result >> 31; }" : "")}}
                }
                return result;
            }
            """;
    }

    /// <summary>
    /// What fills a vector: with elements of one size, of which many are the least, the greatest, or near to those or to
    /// zero.
    /// </summary>
    private const string VectorsInDriver = """
        static u64 element(int bits) {
            u64 value = next(), least = 1ull << (bits - 1);
            switch (next() % 4) {
                case 0: return least + value % 5 - 2;
                case 1: return value % 5 - 2;
                case 2: return value >> (value % 64);
                default: return value;
            }
        }
        static void fill(unsigned char *vector) {
            int size = 1 << next() % 4;
            for (int at = 0; at < 16; at += size) {
                u64 value = element(size * 8);
                for (int b = 0; b < size; b++) vector[at + b] = (unsigned char)(value >> (8 * b));
            }
        }
        """;

    /// <summary>
    /// What fills a vector with numbers of floating point: special ones, small ones with few digits, ones near to the limits of
    /// integers, and any; and what makes one of all that are none.
    /// </summary>
    private static string PointsInDriver(IReadOnlyList<PointsOfPiece> pieces) => $$"""
        static const struct piece { unsigned char from, to, quiet; } pieces[] = { {{string.Join(", ", pieces.Select(static piece => $"{{{piece.From}, {piece.To}, {(piece.IsQuiet ? 1 : 0)}}}"))}} };
        static int digits(int size) { return size == 2 ? 10 : size == 4 ? 23 : 52; }
        static u64 bits_of(void *place, int size) {
            u64 value = 0;
            for (int b = 0; b < size; b++) value |= (u64)((unsigned char *)place)[b] << (8 * b);
            return value;
        }
        static void put(void *place, int size, u64 value) {
            for (int b = 0; b < size; b++) ((unsigned char *)place)[b] = (unsigned char)(value >> (8 * b));
        }
        /* number * 2^power, for a number that has no more digits than there are */
        static u64 point(int size, u64 number, int power) {
            int all = digits(size), bias = (1 << (size * 8 - 2 - all)) - 1, top = 0;
            if (number == 0) return 0;
            while (number >> top > 1) top++;
            return (u64)(top + power + bias) << all | (number << (all - top) & ((1ull << all) - 1));
        }
        static u64 element(int size, int quiet) {
            static const signed char limits[][8] = { { 7, 8, 10, 11, 14, 15, 15, 15 }, { 7, 15, 16, 23, 31, 32, 63, 64 }, { 15, 31, 32, 52, 53, 63, 64, 64 } };
            int all = digits(size);
            u64 value = next(), kind = next() % 8, sign = (next() & 1) << (size * 8 - 1), mask = size == 8 ? ~0ull : (1ull << size * 8) - 1;
            u64 infinite = (mask >> 1) & ~((1ull << all) - 1), quietly = 1ull << (all - 1);
            switch (kind) {
                case 0: {
                    u64 special[] = { 0, infinite, infinite | quietly, infinite | (quiet ? quietly : 0) | 5, 1, (1ull << all) - 1, 1ull << all, infinite - 1 };
                    return special[value % 8] | sign;
                }
                case 1: return point(size, value % 9, -1) | sign;
                case 2: return point(size, value % 1000, -(int)(next() % 6)) | sign;
                case 3: return point(size, 1, limits[size >> 2][value % 8]) + next() % 5 - 2 | sign;
                case 4: return (point(size, 1, (int)(value % 8) - 4) | (next() & ((1ull << all) - 1))) | sign;
                case 5: return point(size, 1, 0) | sign;
                default:
                    value &= mask;
                    return quiet && (value & infinite) == infinite ? value | quietly : value;
            }
        }
        static void fill(unsigned char *vector, const struct piece *piece) {
            for (int at = 0; at < 16; at += piece->from) put(vector + at, piece->from, element(piece->from, piece->quiet));
        }
        static void join(unsigned char *vector, int size) {
            if (size == 0) return;
            u64 most = (size == 8 ? ~0ull : (1ull << size * 8) - 1) >> 1, infinite = most & ~((1ull << digits(size)) - 1);
            for (int at = 0; at < 16; at += size) if ((bits_of(vector + at, size) & most) > infinite) put(vector + at, size, most);
        }
        """;

    /// <summary>The program's modules for Rilica: the assembly as an object, and the C as bitcode.</summary>
    public static Module[] Modules(InstructionGroup group) =>
    [
        MachineCodeObject.Read(Clang.Run(AssemblyOf(group), "input.S", s_assemblerOptions, Clang.TripleAArch64), "tests.o"),
        Clang.CompileToModule(DriverOf(group), Clang.TripleAArch64, []),
    ];

    // ---- On a processor ----

    /// <summary>Whether there is something here that runs programs for AArch64: the host itself, or QEMU with a compiler for it.</summary>
    public static bool CanRunNatively =>
        RuntimeInformation.OSArchitecture == Architecture.Arm64 && !OperatingSystem.IsWindows() ? Clang.Path is not null : Emulator is not null && CrossCompiler is not null;

    /// <summary>
    /// Whether what runs programs here has the instructions of a group. QEMU has them all, and of Apple's processors the first
    /// lacks those for matrices only. A Raspberry Pi 4 has neither those for ciphers nor halves.
    /// </summary>
    public static bool HasInstructionsOf(InstructionGroup group)
    {
        if (group.Needs is not { } needed || RuntimeInformation.OSArchitecture != Architecture.Arm64)
        {
            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            return !needed.Contains("i8mm") || Run("sysctl", ["-n", "hw.optional.arm.FEAT_I8MM"]).Trim() == "1";
        }

        string[] features = [.. File.ReadLines("/proc/cpuinfo").Where(static line => line.StartsWith("Features", StringComparison.Ordinal)).Take(1).SelectMany(static line => line.Split(' '))];
        return needed.All(features.Contains);
    }

    private static string? Emulator => Find("qemu-aarch64-static") ?? Find("qemu-aarch64");

    private static string? CrossCompiler => Find("aarch64-linux-gnu-gcc");

    private static string? Find(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator)
        .Select(directory => Path.Combine(directory, name))
        .FirstOrDefault(File.Exists);

    /// <summary>What a processor says of each piece.</summary>
    public static ulong[] RunNatively(InstructionGroup group)
    {
        string directory = Directory.CreateTempSubdirectory("rilica-instructions-").FullName;
        try
        {
            string assembly = Path.Combine(directory, "tests.S"), driver = Path.Combine(directory, "driver.c"), program = Path.Combine(directory, "program");
            File.WriteAllText(assembly, AssemblyOf(group, OperatingSystem.IsMacOS() ? "_" : ""));
            File.WriteAllText(driver, $$"""
                #include <stdio.h>
                {{DriverOf(group)}}
                int main(void) { for (int i = 0; i < {{group.Pieces.Count}}; i++) printf("%016llx\n", run(i)); return 0; }
                """);
            bool isHost = RuntimeInformation.OSArchitecture == Architecture.Arm64;
            string[] options = [.. s_assemblerOptions, "-O1", "-w", "-o", program, driver, assembly];
            Run(isHost ? Clang.Path! : CrossCompiler!, isHost ? [.. Clang.NativeOptions, .. options] : ["-static", .. options]);
            string output = isHost ? Run(program, []) : Run(Emulator!, [program]);
            return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => Convert.ToUInt64(line, 16))];
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Run(string file, string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{file} failed ({process.ExitCode}): {errors.Result}");
    }
}
