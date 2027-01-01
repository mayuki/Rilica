namespace Rilica.Runtime.Tests;

/// <summary>
/// What a C library's functions for strings are made of, against loops over the bytes: strings of each length at each place of a vector, up to the end of a memory, behind which
/// a byte that is read is a fault.
/// </summary>
public sealed unsafe class StringFunctionTests : IDisposable
{
    private const int Size = 65536;
    private const byte Sought = 0x80;

    private readonly LinearMemory _memory = LinearMemory.TryAllocateGuarded(Size) ?? throw new InvalidOperationException("no guarded memory on this host");

    private byte* End => (byte*)_memory.Pointer + Size;

    private static IEnumerable<int> Lengths => Enumerable.Range(0, 70).Concat([95, 96, 97, 127, 128, 129, 200, 255, 256, 257, 300, 513, 4095, 4096, 4097, 9000]);

    // How far the end of a string is from the end of the memory
    private static IEnumerable<int> Gaps => Enumerable.Range(0, 34).Concat([63, 64, 100]);

    public void Dispose() => _memory.Dispose();

    /// <summary>A string that ends so many bytes before an address. What is looked for is before it and after it as well.</summary>
    private static byte* Text(byte* end, int length, int gap)
    {
        byte* text = end - gap - 1 - length;
        for (int i = 0; i < length; i++)
        {
            byte value = (byte)((i * 37) + 1);
            text[i] = value is 0 or Sought ? (byte)1 : value;
        }

        text[length] = 0;
        (text[-3], text[-2], text[-1]) = (Sought, 0, Sought);
        if (gap > 0)
        {
            text[length + 1] = Sought;
        }

        return text;
    }

    private static IEnumerable<int> Places(int length) => length < 20 ? Enumerable.Range(0, length) : [0, 1, 15, 16, 17, length / 2, length - 17, length - 2, length - 1];

    [Fact]
    public void FindsTheEndOfAString()
    {
        foreach (int length in Lengths)
        {
            foreach (int gap in Gaps)
            {
                byte* text = Text(End, length, gap);
                Assert.Equal(length, Ops.StringLength((nint)text));
                Assert.Equal(length, Ops.StringFind((nint)text, 0));
                Assert.Equal(length, Ops.StringFind((nint)text, Sought));
                Assert.Equal(length, Ops.MemoryFind((nint)text, 0, length + 1));
                Assert.Equal(-1, Ops.MemoryFind((nint)text, 0, length));
            }
        }
    }

    [Fact]
    public void FindsTheFirstAndTheLastOfAByte()
    {
        foreach (int length in Lengths)
        {
            foreach (int gap in Gaps)
            {
                byte* text = Text(End, length, gap);
                Assert.Equal(-1, Ops.MemoryFind((nint)text, Sought, length));
                Assert.Equal(-1, Ops.MemoryFindLast((nint)text, Sought, length));
                foreach (int at in Places(length))
                {
                    byte there = text[at];
                    text[at] = Sought;

                    // (only the lowest 8 bits of the number say which byte it is)
                    Assert.Equal(at, Ops.StringFind((nint)text, unchecked((int)0xFFFFFF00) | Sought));
                    Assert.Equal(at, Ops.MemoryFind((nint)text, 0x100 | Sought, length));
                    Assert.Equal(at, Ops.MemoryFind((nint)text, Sought, at + 1));
                    Assert.Equal(-1, Ops.MemoryFind((nint)text, Sought, at));

                    // A run that is said to be longer than the memory
                    Assert.Equal(at, Ops.MemoryFind((nint)text, Sought, -1));
                    Assert.Equal(at, Ops.MemoryFind((nint)text, Sought, long.MaxValue));
                    Assert.Equal(at, Ops.MemoryFindLast((nint)text, 0x100 | Sought, length));
                    Assert.Equal(-1, Ops.MemoryFindLast((nint)text + at + 1, Sought, length - at - 1));

                    // Of two the first and the last
                    byte first = text[0];
                    text[0] = Sought;
                    Assert.Equal(0, Ops.StringFind((nint)text, Sought));
                    Assert.Equal(0, Ops.MemoryFind((nint)text, Sought, length));
                    Assert.Equal(at, Ops.MemoryFindLast((nint)text, Sought, length));
                    text[0] = first;
                    text[at] = there;
                }
            }
        }
    }

    [Fact]
    public void ComparesStrings()
    {
        foreach (int length in Lengths)
        {
            foreach (int gap in Gaps)
            {
                // (the other one is at another place of a page)
                byte* left = Text(End, length, gap), right = Text(End - 30_000, length, gap * 7 % 50);
                Compare(length, 0, -1, length + 1, length, length / 2);
                foreach (int at in Places(length))
                {
                    (byte leftThere, byte rightThere) = (left[at], right[at]);

                    // The byte is greater without a sign and less with one, and what comes after it is another
                    (left[at], right[at]) = (0x90, 0x10);
                    Compare(at, 0x80, -1, length + 1, at + 1);
                    Compare(at, 0, at, 0);

                    // The one ends before the other
                    (left[at], right[at]) = (0x90, 0);
                    Compare(at, 0x90, -1, length + 1, at + 1);

                    // Both end, and are not the same behind that
                    (left[at], right[at]) = (0, 0);
                    (byte last, left[length]) = (left[length], 7);
                    Compare(length, 0, -1, length + 1);
                    (left[length], left[at], right[at]) = (last, leftThere, rightThere);
                }

                void Compare(int at, int expected, params ReadOnlySpan<long> most)
                {
                    foreach (long each in most)
                    {
                        Assert.Equal(expected, Ops.StringCompare((nint)left, (nint)right, each));
                        Assert.Equal(-expected, Ops.StringCompare((nint)right, (nint)left, each));
                    }
                }
            }
        }
    }

    [Fact]
    public void CopiesAString()
    {
        foreach (int length in Lengths)
        {
            foreach (int gap in Gaps)
            {
                byte* text = Text(End, length, gap), to = (byte*)_memory.Pointer + 100 + gap;
                new Span<byte>(to - 1, length + 3).Fill(0xCC);
                Assert.Equal(length, Ops.StringCopy((nint)to, (nint)text));
                Assert.True(new ReadOnlySpan<byte>(to, length + 1).SequenceEqual(new ReadOnlySpan<byte>(text, length + 1)));
                Assert.Equal((0xCC, 0xCC), (to[-1], to[length + 1]));
            }
        }
    }
}
