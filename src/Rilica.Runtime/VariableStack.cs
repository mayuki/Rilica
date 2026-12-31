using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// Memory for the variables of C functions whose size is known only when the function runs (<c>int a[n]</c>, <c>alloca</c>),
/// where the program's pointers are addresses of the host. A function has room for small ones in its own frame, and asks here
/// for a piece where they need more. Each thread has its own.
/// </summary>
/// <remarks>
/// A function gives its pieces back when it returns. Where an exception or <c>longjmp</c> leaves it, it does not, and they are
/// found later: every piece says where the frame of its function is, and a function that runs has the frames of all others that
/// have not ended above its own. So a piece whose frame is below, or at the same place, belongs to a function that has ended.
/// </remarks>
public static unsafe class VariableStack
{
    // The memory comes from arrays, so that nothing has to be given back when the thread ends. What is kept for the next time
    // is no more than MostKept
    private const int LeastArea = 1 << 16, MostKept = 1 << 23;
    private const int Alignment = 64;

    [ThreadStatic]
    private static Areas? t_areas;

    /// <summary>Gives a function memory that is its own until it returns, or takes another piece.</summary>
    /// <param name="frame">The address of the function's frame, by which its pieces are known.</param>
    /// <param name="current">Where the memory begins that the function has used so far: its last piece, or the room in its frame.</param>
    /// <param name="size">The bytes that it needs.</param>
    /// <returns>Where the piece begins.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Take(long frame, long current, long size)
    {
        var areas = t_areas ??= new Areas();
        areas.GiveBack(frame, current);
        return areas.Take(frame, size);
    }

    /// <summary>Gives back what a function has taken that returns now.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void GiveBack(long frame) => t_areas?.GiveBack(frame, current: 0);

    /// <summary>How many pieces the thread has, those of functions included that ended by an exception.</summary>
    internal static int Pieces => t_areas?.Count ?? 0;

    private sealed class Areas
    {
        private readonly List<byte[]> _areas = [];
        private readonly List<Piece> _pieces = [];

        // What the last of the areas is used up to, and one that is not used now
        private long _used;
        private byte[]? _spare;

        public int Count => _pieces.Count;

        public long Take(long frame, long size)
        {
            // (more than an array may have; a stack would have ended long before)
            if ((ulong)size > (ulong)(Array.MaxLength - Alignment))
            {
                throw new InsufficientExecutionStackException($"A function needs {(ulong)size} bytes for a variable, which is more than it can have.");
            }

            var piece = new Piece(frame, _areas.Count, _used);
            if (_areas.Count == 0 || Next(_areas[^1], _used) + size > End(_areas[^1]))
            {
                long least = Math.Max(size + Alignment, _areas.Count == 0 ? LeastArea : Math.Min(2L * _areas[^1].Length, MostKept));
                var area = _spare is { } spare && spare.Length >= size + Alignment ? spare : GC.AllocateUninitializedArray<byte>((int)least, pinned: true);
                _spare = null;
                _areas.Add(area);
                _used = 0;
            }

            long begin = Next(_areas[^1], _used);
            _used = begin + size - Address(_areas[^1]);
            _pieces.Add(piece with { Begin = begin });
            return begin;
        }

        public void GiveBack(long frame, long current)
        {
            while (_pieces is [.., var last] && (last.Frame < frame || (last.Frame == frame && last.Begin != current)))
            {
                if (_areas.Count > last.AreasBefore)
                {
                    // The larger one stays
                    var area = _areas[^1];
                    _areas.RemoveAt(_areas.Count - 1);
                    if (area.Length <= MostKept && area.Length > (_spare?.Length ?? 0))
                    {
                        _spare = area;
                    }
                }

                _used = last.UsedBefore;
                _pieces.RemoveAt(_pieces.Count - 1);
            }
        }

        private static long Address(byte[] area) => (long)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(area));

        private static long End(byte[] area) => Address(area) + area.Length;

        private static long Next(byte[] area, long used) => (Address(area) + used + Alignment - 1) & -Alignment;
    }

    /// <summary>A piece, and what there was before it: so many areas, and so much of the last one in use.</summary>
    private readonly record struct Piece(long Frame, int AreasBefore, long UsedBefore)
    {
        public long Begin { get; init; }
    }
}
