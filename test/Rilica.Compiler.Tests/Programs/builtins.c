// What a C compiler turns into intrinsics: overflow checks, byte swaps, bit counts, rotations, minima, orderings.
extern void emit(long value);

static __attribute__((noinline)) long overflow32(int a, int b)
{
    int s; unsigned u;
    long sum = 0;
    sum += __builtin_add_overflow(a, b, &s) + 2L * s;
    sum += 3 * __builtin_sub_overflow(a, b, &s) + 5L * s;
    sum += 7 * __builtin_mul_overflow(a, b, &s) + 11L * s;
    sum += 13 * __builtin_add_overflow((unsigned)a, (unsigned)b, &u) + 17L * u;
    sum += 19 * __builtin_sub_overflow((unsigned)a, (unsigned)b, &u) + 23L * u;
    sum += 29 * __builtin_mul_overflow((unsigned)a, (unsigned)b, &u) + 31L * u;
    return sum;
}

static __attribute__((noinline)) long overflow64(long a, long b)
{
    long s; unsigned long u;
    long sum = 0;
    sum += __builtin_add_overflow(a, b, &s) + 2 * s;
    sum += 3 * __builtin_sub_overflow(a, b, &s) + 5 * s;
    sum += 7 * __builtin_mul_overflow(a, b, &s) + 11 * s;
    sum += 13 * __builtin_add_overflow((unsigned long)a, (unsigned long)b, &u) + 17 * (long)u;
    sum += 19 * __builtin_sub_overflow((unsigned long)a, (unsigned long)b, &u) + 23 * (long)u;
    sum += 29 * __builtin_mul_overflow((unsigned long)a, (unsigned long)b, &u) + 31 * (long)u;
    return sum;
}

static __attribute__((noinline)) long overflow_narrow(short a, short b)
{
    short s; unsigned char u; signed char c;
    long sum = 0;
    sum += __builtin_add_overflow(a, b, &s) + 2L * s;
    sum += 3 * __builtin_mul_overflow(a, b, &s) + 5L * s;
    sum += 7 * __builtin_add_overflow((unsigned char)a, (unsigned char)b, &u) + 11L * u;
    sum += 13 * __builtin_sub_overflow((unsigned char)a, (unsigned char)b, &u) + 17L * u;
    sum += 19 * __builtin_mul_overflow((signed char)a, (signed char)b, &c) + 23L * c;
    return sum;
}

static __attribute__((noinline)) long bits(unsigned long v)
{
    long sum = 0;
    sum += __builtin_bswap16((unsigned short)v);
    sum += 3L * __builtin_bswap32((unsigned)v);
    sum += 5 * (long)__builtin_bswap64(v);
    sum += 7 * __builtin_popcountl(v) + 11 * __builtin_popcount((unsigned)v);
    if (v != 0) sum += 13 * __builtin_clzl(v) + 17 * __builtin_ctzl(v);
    if ((unsigned)v != 0) sum += 19 * __builtin_clz((unsigned)v) + 23 * __builtin_ctz((unsigned)v);
    // A count of leading zeros that is defined for zero
    sum += 29 * (v ? __builtin_clzl(v) : 64) + 31 * (v ? __builtin_ctzl(v) : 64);
    unsigned short narrow = (unsigned short)v;
    sum += 37 * (narrow ? __builtin_clz(narrow) - 16 : 16);
    return sum;
}

static __attribute__((noinline)) long rotations(unsigned long v, unsigned n)
{
    unsigned w = (unsigned)v;
    unsigned short h = (unsigned short)v;
    unsigned char c = (unsigned char)v;
    long sum = 0;
    sum += (long)((v << (n & 63)) | (v >> (-n & 63)));
    sum += 3 * (long)((v >> (n & 63)) | (v << (-n & 63)));
    sum += 5L * ((w << (n & 31)) | (w >> (-n & 31)));
    sum += 7L * ((w >> (n & 31)) | (w << (-n & 31)));
    sum += 11L * (unsigned short)((h << (n & 15)) | (h >> (-n & 15)));
    sum += 13L * (unsigned char)((c << (n & 7)) | (c >> (-n & 7)));
    return sum;
}

static __attribute__((noinline)) long extremes(long a, long b)
{
    unsigned long ua = a, ub = b;
    int ia = (int)a, ib = (int)b;
    unsigned char ca = (unsigned char)a, cb = (unsigned char)b;
    short sa = (short)a, sb = (short)b;
    long sum = 0;
    sum += a < b ? a : b;
    sum += 3 * (a > b ? a : b);
    sum += 5 * (long)(ua < ub ? ua : ub);
    sum += 7 * (long)(ua > ub ? ua : ub);
    sum += 11L * (ia < ib ? ia : ib) + 13L * (ia > ib ? ia : ib);
    sum += 17L * (ca < cb ? ca : cb) + 19L * (ca > cb ? ca : cb);
    sum += 23L * (sa < sb ? sa : sb) + 29L * (sa > sb ? sa : sb);
    sum += 31 * (a < 0 ? -a : a) + 37L * (ia < 0 ? -ia : ia);
    // Saturating subtraction and addition, as a compiler recognizes them
    sum += 41 * (long)(ua > ub ? ua - ub : 0);
    unsigned long added = ua + ub;
    sum += 43 * (long)(added < ua ? ~0UL : added);
    return sum;
}

// Which of two values is the lesser, as -1, 0 or 1: a comparison function of a sort. clang 19 and later make one
// intrinsic of it (llvm.ucmp, llvm.scmp)
struct span { unsigned long start, end; };

static __attribute__((noinline)) int order_spans(const struct span *a, const struct span *b)
{
    if (a->start < b->start) return -1;
    if (a->start > b->start) return 1;
    return 0;
}

static __attribute__((noinline)) long orderings(long a, long b)
{
    unsigned long ua = a, ub = b;
    int ia = (int)a, ib = (int)b;
    unsigned ja = (unsigned)a, jb = (unsigned)b;
    short sa = (short)a, sb = (short)b;
    unsigned char ca = (unsigned char)a, cb = (unsigned char)b;
    struct span x = { ua, 0 }, y = { ub, 0 };
    long sum = order_spans(&x, &y);
    sum += 2 * ((a < b) ? -1 : (a > b));
    sum += 3 * ((ua < ub) ? -1 : (ua > ub));
    sum += 5 * ((ia > ib) - (ia < ib));
    sum += 7 * ((ja < jb) ? -1 : (ja > jb) ? 1 : 0);
    sum += 11 * ((sa < sb) ? -1 : (sa > sb));
    sum += 13 * ((ca < cb) ? -1 : (ca > cb));
    // The result as a narrower and as a wider integer than the comparison's own
    signed char narrow = (ua < ub) ? -1 : (ua > ub);
    sum += 17L * narrow;
    long wide = (ia < ib) ? -1L : (long)(ia > ib);
    sum += 19 * wide;
    return sum;
}

void run(void)
{
    static const int ints[] = { 0, 1, -1, 2147483647, -2147483647 - 1, 65536, -65536, 46341, 123456789 };
    for (unsigned i = 0; i < 9; i++)
        for (unsigned j = 0; j < 9; j++) emit(overflow32(ints[i], ints[j]));
    static const long longs[] = { 0, 1, -1, 0x7FFFFFFFFFFFFFFFL, -0x7FFFFFFFFFFFFFFFL - 1, 1L << 32, -(1L << 32), 3037000500L, 0x123456789ABCDEFL };
    for (unsigned i = 0; i < 9; i++)
        for (unsigned j = 0; j < 9; j++) emit(overflow64(longs[i], longs[j]));
    static const short shorts[] = { 0, 1, -1, 32767, -32768, 255, 256, 181, -182, 127, -128 };
    for (unsigned i = 0; i < 11; i++)
        for (unsigned j = 0; j < 11; j++) emit(overflow_narrow(shorts[i], shorts[j]));
    unsigned long v = 1;
    for (int i = 0; i < 70; i++) {
        emit(bits(v));
        emit(rotations(v, (unsigned)i));
        emit(extremes((long)v, (long)(v * 0x9E3779B97F4A7C15UL)));
        v = v * 6364136223846793005UL + (i < 3 ? 0 : 1442695040888963407UL);
    }
    emit(bits(0));
    emit(rotations(0x8000000000000001UL, 0));
    for (unsigned i = 0; i < 9; i++)
        for (unsigned j = 0; j < 9; j++) emit(orderings(longs[i], longs[j]));
    for (unsigned i = 0; i < 11; i++)
        for (unsigned j = 0; j < 11; j++) emit(orderings(shorts[i], shorts[j] * 257L));
}
