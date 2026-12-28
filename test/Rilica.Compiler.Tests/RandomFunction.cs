using System.Text;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A function of random statements, with branches, loops, switches, jumps to its end and returns among each other, on values
/// of several types. The parts of it begin and end anywhere, and return in many ways, with other values of the same variables.
/// </summary>
internal sealed class RandomFunction(int seed)
{
    private const int Numbers = 7;
    private readonly Random _random = new(seed);
    private int _loops;

    private string Number() => _random.Next(6) switch
    {
        0 => $"{_random.Next(-9, 99)}L",
        1 => $"p{_random.Next(6)}",
        _ => $"n{_random.Next(Numbers)}",
    };

    private string Expression() => _random.Next(9) switch
    {
        0 => Number(),
        1 => $"({Number()} ^ {Number()})",
        2 => $"({Number()} * {_random.Next(3, 77)} + {Number()})",
        3 => $"(long)((unsigned long){Number()} >> {_random.Next(1, 40)})",
        4 => $"m[{Number()} & 15]",
        5 => $"work({Number()})",
        6 => $"(int)({Number()} - {Number()})",
        7 => $"(long)(r{_random.Next(2)} * 8)",
        _ => $"({Number()} < {Number()} ? {Number()} : {Number()})",
    };

    private string Block(int depth, bool isInLoop, int statements)
    {
        var text = new StringBuilder("{ ");
        for (int i = 0; i < statements; i++)
        {
            text.Append(Statement(depth, isInLoop)).Append('\n');
        }

        return text.Append('}').ToString();
    }

    private string Statement(int depth, bool isInLoop)
    {
        int kind = _random.Next(depth > 0 ? 19 : 11);
        return kind switch
        {
            <= 5 => $"n{_random.Next(Numbers)} {(_random.Next(2) == 0 ? "=" : "+=")} {Expression()};",
            6 => $"m[{Number()} & 15] = {Expression()};",
            7 => $"r{_random.Next(2)} = r{_random.Next(2)} * 0.5 + (double)(short){Number()};",
            8 => $"w = w * 3 + (four) {{ (int){Number()}, 1, (int){Number()}, 7 }};",
            9 => $"n{_random.Next(Numbers)} = {_random.Next(100)};",
            10 => _random.Next(8) switch { 0 => $"if ({Condition()}) return {Number()};", 1 => $"if ({Condition()}) goto done;", < 5 when isInLoop => $"if ({Condition()}) {(_random.Next(2) == 0 ? "break" : "continue")};", _ => $"n0 ^= w[{_random.Next(4)}];" },
            <= 14 => $"if ({Condition()}) {Block(depth - 1, isInLoop, _random.Next(1, 6))} else {Block(depth - 1, isInLoop, _random.Next(0, 5))}",
            <= 16 => $"for (int i{++_loops} = 0; i{_loops} < {_random.Next(1, 7)}; i{_loops}++) {Block(depth - 1, true, _random.Next(1, 6))}",
            _ => $"switch ({Number()} & 7) {{ {string.Concat(Enumerable.Range(0, 7).Select(k => $"case {k}: {Block(depth - 1, isInLoop: false, _random.Next(1, 5))} {(_random.Next(4) == 0 ? "" : "break;")}\n"))} }}",
        };
    }

    private string Condition()
    {
        string condition = _random.Next(3) switch { 0 => $"{Number()} & {1 << _random.Next(5)}", 1 => $"{Number()} < {Number()}", _ => $"r{_random.Next(2)} > {_random.Next(50)}" };
        return _random.Next(3) == 0 ? $"__builtin_expect(!!({condition}), {_random.Next(2)})" : condition;
    }

    public string Source() => $$"""
        typedef int four __attribute__((vector_size(16)));
        static long count, m[16];
        __attribute__((noinline)) static long work(long value) { return value * 7 + ++count; }
        __attribute__((noinline)) static long f(long p0, long p1, long p2, long p3, long p4, long p5)
        {
            long {{string.Join(", ", Enumerable.Range(0, Numbers).Select(static i => $"n{i} = p{i % 6} + {i}"))}};
            double r0 = 1, r1 = p2 & 63;
            four w = { 1, 2, 3, 4 };
            {{Block(3, isInLoop: false, 12)}}
            done:
            {{string.Concat(Enumerable.Range(1, Numbers - 1).Select(static i => $"n0 = n0 * 31 + n{i};\n"))}}
            return n0 ^ (long)(r0 + r1) ^ w[0] ^ ((long)w[2] << 20);
        }
        __attribute__((visibility("default"))) long long run(int round)
        {
            unsigned long x = round * 0x9E3779B97F4A7C15ul + 1, hash = 0;
            count = 0;
            for (int i = 0; i < 16; i++) m[i] = (x *= 0xD1342543DE82EF95ul) >> 40;
            for (int i = 0; i < 4; i++) hash = hash * 31 + f(x >> 50, x >> 3, i, x >> 60, round, (int)x);
            for (int i = 0; i < 16; i++) hash = hash * 31 + m[i];
            return hash * 31 + count;
        }
        """;
}
