namespace Rilica.Runtime.Tests;

/// <summary>The function table as the runtime makes it: by itself, where pointers are numbers, and before a program's data.</summary>
public unsafe class FunctionTableTests
{
    private const long DataSize = 100;

    /// <summary>A program's data with room for a table of 3 functions and 2 callbacks before it, as the compiler asks for.</summary>
    private static nint CreateData() => Ops.CreateImage(0, 0, 0, 0, DataSize, alignment: 64, before: 128);

    [Fact]
    public void APointerIsTheAddressOfAnEntryBeforeTheData()
    {
        nint data = CreateData();
        var table = new FunctionTable(data, functions: 3, callbacks: 2);
        Assert.Equal((0, 5), ((int)(data % 64), table.Size));
        Assert.All(Enumerable.Range(0, 5), i => Assert.Equal(FunctionTable.NoType, table.GetType(i)));

        // The entries are one before the other, and the data is as it was
        table.Set(1, 1001, type: 7, shape: 3);
        table.Set(2, 1002, type: 8);
        nint one = data - 32, two = data - 48;
        Assert.Equal(1001, *(nint*)one);
        Assert.Equal(7, *(int*)(one + FunctionTable.TypeOffset));
        Assert.Equal(1002, *(nint*)two);
        Assert.Equal((1001, 7), (table.GetFunction(1), table.GetType(1)));
        Assert.False(new ReadOnlySpan<byte>((void*)data, (int)DataSize).ContainsAnyExcept((byte)0));

        // What machine code asks is asked by the pointer, whatever that is
        Assert.Equal((3, 0), (table.GetShape(one), table.GetShape(two)));
        Assert.All([0, one + 1, one - 1, data, data - 96, 1, long.MinValue, long.MaxValue], pointer => Assert.Equal(0, table.GetShape(pointer)));
        Ops.ReleaseImage(data, DataSize, before: 128);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACallbackHasAPointerUntilItIsFreed(bool isBeforeData)
    {
        nint data = isBeforeData ? CreateData() : 0;
        using var table = isBeforeData ? new FunctionTable(data, functions: 3, callbacks: 2) : new FunctionTable(functions: 3, callbacks: 2);
        long first = table.CreateCallback(1001, type: 5), second = table.CreateCallback(1002, type: 5);
        Assert.Equal(isBeforeData ? (data - 64, data - 80) : (3, 4), (first, second));
        Assert.Equal((1001, 1002), (table.GetFunction(3), table.GetFunction(4)));
        Assert.Throws<InvalidOperationException>(() => table.CreateCallback(1003, type: 5));

        // Null is none. What is not a callback's is refused, a function of the program's own too, and one that was freed
        table.RemoveCallback(0);
        table.RemoveCallback(first);
        Assert.Equal((FunctionTable.NoType, 5), (table.GetType(3), table.GetType(4)));
        long own = isBeforeData ? data - 48 : 2, past = isBeforeData ? data - 96 : 5;
        Assert.All([first, own, past, second + 1, -1], pointer => Assert.Throws<ArgumentException>("pointer", () => table.RemoveCallback(pointer)));
        Assert.Equal(first, table.CreateCallback(1003, type: 6));
        Assert.Equal((1003, 6), (table.GetFunction(3), table.GetType(3)));
    }

    /// <summary>A method that is given a pointer wherever one is needed has one entry, whoever asks, and no one frees it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASharedCallbackHasOnePointer(bool isBeforeData)
    {
        nint data = isBeforeData ? Ops.CreateImage(0, 0, 0, 0, DataSize, alignment: 64, before: 16 * 12) : 0;
        using var table = isBeforeData ? new FunctionTable(data, functions: 3, callbacks: 9) : new FunctionTable(functions: 3, callbacks: 9);
        long own = table.CreateCallback(1001, type: 5), shared = table.ShareCallback(1001, type: 5), other = table.ShareCallback(1001, type: 6);
        Assert.Equal(3, new[] { own, shared, other }.Distinct().Count());
        Assert.Equal((shared, other), (table.ShareCallback(1001, type: 5), table.ShareCallback(1001, type: 6)));

        // Null is null. What others have is refused, and one that is one's own is not, though it is of the same method
        Assert.Equal(0, table.ShareCallback(0, type: 5));
        Assert.Contains("shared", Assert.Throws<ArgumentException>("pointer", () => table.RemoveCallback(shared)).Message);
        table.RemoveCallback(own);
        Assert.Equal(shared, table.ShareCallback(1001, type: 5));

        // Several threads get the same pointers, each time as many as there are methods
        long[][] all = [.. Enumerable.Range(0, 8).AsParallel().WithDegreeOfParallelism(8).Select(_ => Enumerable.Range(0, 7).Select(i => table.ShareCallback(2000 + i, type: 5)).ToArray())];
        Assert.All(all, pointers => Assert.Equal(all[0], pointers));
        Assert.Equal(7, all[0].Distinct().Count());
        Assert.Throws<InvalidOperationException>(() => table.ShareCallback(3000, type: 5));
        Assert.Equal(all[0][0], table.ShareCallback(2000, type: 5));
    }

    /// <summary>Of methods that two threads share for the first time at once, each gets its own pointer, and none that of the other.</summary>
    [Fact]
    public void AMethodNeverGetsThePointerOfAnother()
    {
        // (few places, in which two methods often lead to the same one, and a table for each try, since a method is new only once)
        const int Tries = 50_000;
        int arrived = 0, wrong = 0;
        var tables = new FunctionTable[Tries];
        for (int i = 0; i < Tries; i++)
        {
            tables[i] = new FunctionTable(functions: 1, callbacks: 3);
            tables[i].ShareCallback(1, type: 5);
        }

        var threads = Enumerable.Range(0, 2).Select(thread => new Thread(() =>
        {
            for (int i = 0; i < Tries; i++)
            {
                nint method = 2 + (2 * i) + thread;
                Interlocked.Increment(ref arrived);
                for (var wait = default(SpinWait); Volatile.Read(ref arrived) < 2 * (i + 1); wait.SpinOnce(sleep1Threshold: -1))
                {
                }

                if (tables[i].GetFunction((int)tables[i].ShareCallback(method, type: 5)) != method)
                {
                    Interlocked.Increment(ref wrong);
                }
            }
        })).ToList();
        threads.ForEach(static thread => thread.Start());
        threads.ForEach(static thread => thread.Join());
        Array.ForEach(tables, static table => table.Dispose());
        Assert.Equal(0, wrong);
    }

    /// <summary>What is given as a pointer to a function is one of the table's, or a small number, for which a library can have a meaning.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APointerThatIsNoneIsRefused(bool isBeforeData)
    {
        nint data = isBeforeData ? Ops.CreateImage(0, 0, 0, 0, DataSize, alignment: 64, before: 16 * 4) : 0;
        using var table = isBeforeData ? new FunctionTable(data, functions: 2, callbacks: 2) : new FunctionTable(functions: 2, callbacks: 2);
        long callback = table.CreateCallback(1001, type: 5), method = (nint)(delegate*<int>)&One;
        foreach (long pointer in (long[])[callback, 0, 1, -1, 4095, -4095])
        {
            Assert.Equal(pointer, table.CheckPointer(pointer));
        }

        foreach (long pointer in (long[])[method, 4096, -4096, long.MaxValue, long.MinValue, .. isBeforeData ? (long[])[callback + 1, data, table.Address - (16 * 4)] : []])
        {
            Assert.Contains("new(&Method)", Assert.Throws<ArgumentException>("pointer", () => table.CheckPointer(pointer)).Message);
        }

        // (one that was freed is no function until another callback has it, which only addresses tell from a small number)
        table.RemoveCallback(callback);
        if (isBeforeData)
        {
            Assert.Throws<ArgumentException>("pointer", () => table.CheckPointer(callback));
        }

        Assert.Equal(table.CreateCallback(1002, type: 5), table.CheckPointer(callback + (isBeforeData ? -16 : 1)));
        Assert.Equal(table.CreateCallback(1003, type: 5), table.CheckPointer(callback));

        static int One() => 1;
    }

    [Fact]
    public void ACallThatCannotBeMadeSaysWhy()
    {
        nint data = CreateData();
        var table = new FunctionTable(data, functions: 3, callbacks: 2);
        table.Set(1, 1001, type: 7);
        string Of(long pointer) => Assert.IsType<TrapException>(Ops.PointerCallTrap(pointer, data, table.Size, expectedType: 9)).Message;

        Assert.Contains("null", Of(0));
        Assert.Contains("function 1 has type #7, and the call is of type #9", Of(data - 32));
        Assert.Contains("entry 2 of the table is empty", Of(data - 48));
        Assert.All([data, data + 8, data - 24, data - 96, -1], pointer => Assert.Contains($"0x{pointer:x} is no function", Of(pointer)));
    }

    /// <summary>WebAssembly's calls name an entry by 32 bits; the entries may lie on both sides of a multiple of 4 GiB.</summary>
    [Theory]
    [InlineData(0x7f12_3456_0000)]
    [InlineData(0x7f12_8000_0010)]
    [InlineData(0x7f12_0000_0020)]
    public void APointerIsFoundByItsLowerHalf(long data)
    {
        Assert.All(Enumerable.Range(1, 5), i => Assert.Equal(data - (16 * i), Ops.PointerOfLowerHalf((uint)(data - (16 * i)), (nint)data, size: 5)));

        // What is before the entries or after them is no pointer to one, and stays what it is
        Assert.All([data, data + 16, data - 96], pointer => Assert.Equal((uint)pointer, Ops.PointerOfLowerHalf((uint)pointer, (nint)data, size: 5)));
    }
}
