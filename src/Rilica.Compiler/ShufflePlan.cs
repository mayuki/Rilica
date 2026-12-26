namespace Rilica.Compiler;

/// <summary>What gives the bytes that a shuffle is to have, as the runtime's helpers and the JIT have it.</summary>
internal enum ShuffleKind : byte
{
    /// <summary>The first vector as it is, or anything where nothing says what is to be there.</summary>
    Same,

    /// <summary>Elements of the first vector in another order.</summary>
    Permute,

    /// <summary>The first (or last) halves of two vectors, an element of each in turn.</summary>
    ZipLow,
    ZipHigh,

    /// <summary>The bytes from a place on of two vectors that follow each other.</summary>
    Extract,

    /// <summary>Each element of the one or the other vector, in its place.</summary>
    Select,

    /// <summary>Every other element of two vectors that follow each other.</summary>
    UnzipEven,
    UnzipOdd,

    /// <summary>Two elements of 32 bits of the first vector, and two of the second after them.</summary>
    Halves,

    /// <summary>Of each pair of elements the first (or last) of both vectors.</summary>
    TransposeEven,
    TransposeOdd,

    /// <summary>Elements of two vectors in any order: each vector's put in their places, and both joined.</summary>
    Any,
}

/// <summary>
/// How 128 bits are put together from two vectors of 128 bits: which instruction does it, where one does. What the IR
/// says is one mask for each shuffle, in elements of the type that the program has there. An instruction may take the
/// same bytes as wider elements, or the two vectors the other way round.
/// </summary>
/// <param name="Kind">What does it.</param>
/// <param name="Size">The bytes of an element that it is done with.</param>
/// <param name="IsSwapped">Whether the second vector is taken as the first, and the first as the second.</param>
/// <param name="Places">
/// The place of each element of <paramref name="Size"/> bytes among those of both vectors, as they are then in order, or
/// -1 for one that is not used.
/// </param>
/// <param name="Before">
/// What makes one vector of the two first, of which <paramref name="Kind"/> then takes the elements. Null if it takes them
/// of the two themselves.
/// </param>
internal sealed record ShufflePlan(ShuffleKind Kind, int Size, bool IsSwapped, int[] Places, ShufflePlan? Before = null)
{
    public const int Bytes = 16;

    /// <summary>
    /// How many instructions it takes about, on a processor of x64 that has them for few of these. One for Arm has one for
    /// each, but for <see cref="ShuffleKind.Halves"/>, <see cref="ShuffleKind.Select"/> and <see cref="ShuffleKind.Any"/>,
    /// which is one more than its three instructions, for the two constants that they read.
    /// </summary>
    public int Cost => (Before?.Cost ?? 0) + Kind switch
    {
        ShuffleKind.Same => 0,
        ShuffleKind.UnzipEven or ShuffleKind.UnzipOdd => Size == 4 ? 1 : 3,
        ShuffleKind.TransposeEven or ShuffleKind.TransposeOdd => 2,
        ShuffleKind.Any => 4,
        _ => 1,
    };

    /// <summary>
    /// The kind that gives these elements of one vector where it is both of the operands, if there is one: Arm64 has an
    /// instruction for it then.
    /// </summary>
    public ShuffleKind? KindWithItself
    {
        get
        {
            for (var kind = ShuffleKind.ZipLow; kind <= ShuffleKind.TransposeOdd; kind++)
            {
                if (kind is not (ShuffleKind.Select or ShuffleKind.Halves) && Matches(kind, Size, Places, isOfOne: true))
                {
                    return kind;
                }
            }

            return null;
        }
    }

    /// <summary>Finds how to make 16 bytes, each given by its place among the 32 of both vectors, or -1.</summary>
    public static ShufflePlan Of(ReadOnlySpan<int> bytes)
    {
        bool usesFirst = false, usesSecond = false;
        foreach (int place in bytes)
        {
            usesFirst |= place is >= 0 and < Bytes;
            usesSecond |= place >= Bytes;
        }

        // The widest elements that no byte is in another place of
        int size = 8;
        while (ElementsOf(bytes, size) is null)
        {
            size /= 2;
        }

        int[] widest = ElementsOf(bytes, size)!;
        if (!usesSecond || !usesFirst)
        {
            int[] places = usesSecond ? Swap(widest) : widest;
            bool isSame = true;
            for (int i = 0; i < places.Length; i++)
            {
                isSame &= places[i] < 0 || places[i] == i;
            }

            return new ShufflePlan(isSame ? ShuffleKind.Same : ShuffleKind.Permute, size, usesSecond, places);
        }

        ShufflePlan? best = null;
        for (; size > 0; size /= 2)
        {
            int[] places = ElementsOf(bytes, size)!, swapped = Swap(places);
            for (var kind = ShuffleKind.ZipLow; kind < ShuffleKind.Any; kind++)
            {
                foreach (bool isSwapped in (ReadOnlySpan<bool>)[false, true])
                {
                    if (Matches(kind, size, isSwapped ? swapped : places) &&
                        new ShufflePlan(kind, size, isSwapped, isSwapped ? swapped : places) is var plan && (best is null || plan.Cost < best.Cost))
                    {
                        best = plan;
                    }
                }
            }
        }

        return best ?? OfHalves(bytes) ?? new ShufflePlan(ShuffleKind.Any, Bytes / widest.Length, false, widest);
    }

    /// <summary>
    /// The plan for bytes that are all in one half of each vector, which is all that vectors of 64 bits have: the two halves
    /// next to each other, for which there is an instruction whichever they are, and those in any order.
    /// </summary>
    private static ShufflePlan? OfHalves(ReadOnlySpan<int> bytes)
    {
        const int Half = Bytes / 2;
        Span<int> halves = [-1, -1];
        foreach (int place in bytes)
        {
            if (place >= 0)
            {
                ref int half = ref halves[place / Bytes];
                if (half >= 0 && half != place / Half)
                {
                    return null;
                }

                half = place / Half;
            }
        }

        Span<int> joined = stackalloc int[Bytes], places = stackalloc int[Bytes];
        for (int i = 0; i < Bytes; i++)
        {
            joined[i] = (halves[i / Half] * Half) + (i % Half);
            places[i] = bytes[i] < 0 ? -1 : (bytes[i] / Bytes * Half) + (bytes[i] % Half);
        }

        return Of(places) with { Before = Of(joined) };
    }

    /// <param name="isOfOne">Whether both vectors are the same one, whose elements the places are.</param>
    private static bool Matches(ShuffleKind kind, int size, int[] places, bool isOfOne = false)
    {
        int count = places.Length;
        switch (kind)
        {
            case ShuffleKind.Extract:
            {
                int start = StartOf(places);
                start = isOfOne ? start & (count - 1) : start;
                return start > 0 && start < count && All(i => start + i);
            }

            case ShuffleKind.Halves:
                return size == 4 && places[0] < 4 && places[1] < 4 && places[2] is < 0 or >= 4 && places[3] is < 0 or >= 4;

            // (the pairs of elements of 64 bits are the zips)
            case ShuffleKind.UnzipEven:
                return size < 8 && All(static i => 2 * i);
            case ShuffleKind.UnzipOdd:
                return size < 8 && All(static i => (2 * i) + 1);
            case ShuffleKind.TransposeEven:
                return size < 8 && All(i => (i & ~1) + ((i & 1) * count));
            case ShuffleKind.TransposeOdd:
                return size < 8 && All(i => (i | 1) + ((i & 1) * count));
            case ShuffleKind.ZipLow:
                return All(i => (i / 2) + ((i & 1) * count));
            case ShuffleKind.ZipHigh:
                return All(i => ((count + i) / 2) + ((i & 1) * count));
            default:
                for (int i = 0; i < count; i++)
                {
                    if (places[i] >= 0 && places[i] % count != i)
                    {
                        return false;
                    }
                }

                return true;
        }

        bool All(Func<int, int> place)
        {
            for (int i = 0; i < count; i++)
            {
                if (places[i] >= 0 && places[i] != (isOfOne ? place(i) % count : place(i)))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Of elements that follow each other, where the first of them is.</summary>
    public static int StartOf(int[] places)
    {
        int first = Array.FindIndex(places, static place => place >= 0);
        return places[first] - first;
    }

    /// <summary>The same bytes as elements of a size, or null where they are not all of one, in order.</summary>
    private static int[]? ElementsOf(ReadOnlySpan<int> bytes, int size)
    {
        int[] places = new int[bytes.Length / size];
        places.AsSpan().Fill(-1);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] < 0)
            {
                continue;
            }

            int place = bytes[i] / size;
            if (bytes[i] % size != i % size || (places[i / size] >= 0 && places[i / size] != place))
            {
                return null;
            }

            places[i / size] = place;
        }

        return places;
    }

    /// <summary>The same places where the second vector is the first.</summary>
    private static int[] Swap(int[] places) => Array.ConvertAll(places, place => place < 0 ? place : place ^ places.Length);
}
