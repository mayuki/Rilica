using System.Text;

namespace Rilica.Compiler.Tests;

/// <summary>
/// An interpreter whose instructions are random statements, with branches, loops and calls among each other. Its loop holds more values than there are
/// registers that calls keep, which are computed before it, some from others, and are read anywhere: once or several times, before calls and after them.
/// </summary>
internal sealed class RandomInterpreter(int seed)
{
    private const int Constants = 12, Instructions = 20;
    private readonly Random _random = new(seed);
    private int _loops;

    private string Constant(int below = Constants) => $"k{_random.Next(below)}";

    // (some constants are read more often than others, so that the same is read again soon)
    private string Number() => _random.Next(9) switch
    {
        0 => $"{_random.Next(-9, 99)}L",
        1 => "x",
        2 => "y",
        3 or 4 => $"t{_random.Next(2)}",
        5 => $"cells[{_random.Next(3)}]",
        6 => Constant(),
        _ => Constant(3),
    };

    private string Expression() => _random.Next(8) switch
    {
        0 => Number(),
        1 => $"({Number()} ^ {Number()})",
        2 => $"({Number()} * {Constant(3)} + {Number()})",
        3 => $"work({Number()})",
        4 => $"(work({Number()} ^ {Constant(3)}) - {Constant(3)}) * {Constant(3)}",
        5 => $"heap[{Number()} & 15]",
        6 => $"(long)((unsigned long){Number()} >> {_random.Next(1, 40)})",
        _ => $"({Number()} < {Number()} ? {Number()} : {Number()})",
    };

    private string Condition() => _random.Next(3) switch
    {
        0 => $"({Number()} & {1 << _random.Next(4)}) != 0",
        1 => $"{Number()} < {Number()}",
        _ => $"__builtin_expect({Number()} == {Constant(3)}, 0)",
    };

    private string Block(int depth, int statements) => $"{{ {string.Concat(Enumerable.Range(0, statements).Select(_ => Statement(depth) + "\n"))} }}";

    private string Statement(int depth) => _random.Next(depth > 0 ? 14 : 9) switch
    {
        <= 3 => $"t{_random.Next(2)} {(_random.Next(2) == 0 ? "=" : "+=")} {Expression()};",
        4 => $"x = {Expression()};",
        5 => $"y ^= {Expression()};",
        6 => $"cells[{_random.Next(3)}] = {Expression()};",
        7 => $"heap[{Number()} & 15] = {Expression()};",
        8 => _random.Next(3) switch { 0 => $"if ({Condition()}) break;", 1 => $"if (*code != 255 && {Condition()}) code++;", _ => $"work({Constant()});" },
        <= 11 => $"if ({Condition()}) {Block(depth - 1, _random.Next(1, 4))} else {Block(depth - 1, _random.Next(0, 4))}",
        _ => $"for (long i{++_loops} = 0; i{_loops} < ({Number()} & 7); i{_loops}++) {Block(depth - 1, _random.Next(1, 4))}",
    };

    public string Source()
    {
        // What is computed before the loop is read there as well, by what comes after it
        var before = new StringBuilder();
        for (int i = 0; i < Constants; i++)
        {
            before.Append($"long k{i} = heap[{i}]").Append(i == 0 ? "" : _random.Next(5) switch
            {
                0 => $" ^ {Constant(i)}",
                1 => $" + {Constant(i)} * {Constant(i)}",
                2 => $" + work({Constant(i)})",
                3 => $" + (work({Constant(i)}) & {Constant(i)}) + {Constant(i)}",
                _ => "",
            }).Append(";\n");
        }

        string cases = string.Concat(Enumerable.Range(0, Instructions).Select(i => $"case {i}: {{ long t0 = {Number().Replace('t', 'k')}, t1 = {i}; {Block(2, _random.Next(1, 6))} break; }}\n"));
        return $$"""
            static long count, memory[16];
            __attribute__((noinline)) static long work(long value) { return value * 7 + ++count; }
            __attribute__((noinline)) static long f(const unsigned char *code, long x, long *heap)
            {
                long cells[3] = { x, 5, 7 }, y = 0;
                {{before}}
                __asm__ volatile("" : : "r"(cells) : "memory");
                for (;;)
                {
                    switch (*code++)
                    {
                        {{cases}}
                        case 255: goto end;
                        default: y++; break;
                    }
                }
                end:
                return (x ^ y * 31 ^ cells[0] ^ cells[1] * 3 ^ cells[2] * 5) {{string.Concat(Enumerable.Range(0, Constants).Select(static i => $" + k{i} * {i}"))}};
            }
            __attribute__((visibility("default"))) long long run(int round)
            {
                unsigned char code[64];
                unsigned long x = round * 0x9E3779B97F4A7C15ul + 1, hash = 0;
                count = 0;
                for (int i = 0; i < 16; i++) memory[i] = (x *= 0xD1342543DE82EF95ul) >> 40;
                for (int i = 0; i < 64; i++) code[i] = ((x *= 0xD1342543DE82EF95ul) >> 40) % {{Instructions + 1}};
                code[60] = code[61] = code[62] = code[63] = 255;
                hash = f(code, x >> 50, memory);
                for (int i = 0; i < 16; i++) hash = hash * 31 + memory[i];
                return hash * 31 + count;
            }
            """;
    }
}
