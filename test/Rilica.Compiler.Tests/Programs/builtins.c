// What a C compiler turns into intrinsics: overflow checks, byte swaps, bit counts, rotations, minima, orderings.
extern void emit(long long value);

static __attribute__((noinline)) long long overflow32(int a, int b)
{
    int s; unsigned u;
    long long sum = 0;
    sum += __builtin_add_overflow(a, b, &s) + 2LL * s;
    sum += 3 * __builtin_sub_overflow(a, b, &s) + 5LL * s;
    sum += 7 * __builtin_mul_overflow(a, b, &s) + 11LL * s;
    sum += 13 * __builtin_add_overflow((unsigned)a, (unsigned)b, &u) + 17LL * u;
    sum += 19 * __builtin_sub_overflow((unsigned)a, (unsigned)b, &u) + 23LL * u;
    sum += 29 * __builtin_mul_overflow((unsigned)a, (unsigned)b, &u) + 31LL * u;
    return sum;
}

static __attribute__((noinline)) long long overflow64(long long a, long long b)
{
    long long s; unsigned long long u;
    long long sum = 0;
    sum += __builtin_add_overflow(a, b, &s) + 2 * s;
    sum += 3 * __builtin_sub_overflow(a, b, &s) + 5 * s;
    sum += 7 * __builtin_mul_overflow(a, b, &s) + 11 * s;
    sum += 13 * __builtin_add_overflow((unsigned long long)a, (unsigned long long)b, &u) + 17 * (long long)u;
    sum += 19 * __builtin_sub_overflow((unsigned long long)a, (unsigned long long)b, &u) + 23 * (long long)u;
    sum += 29 * __builtin_mul_overflow((unsigned long long)a, (unsigned long long)b, &u) + 31 * (long long)u;
    return sum;
}

static __attribute__((noinline)) long long overflow_narrow(short a, short b)
{
    short s; unsigned char u; signed char c;
    long long sum = 0;
    sum += __builtin_add_overflow(a, b, &s) + 2LL * s;
    sum += 3 * __builtin_mul_overflow(a, b, &s) + 5LL * s;
    sum += 7 * __builtin_add_overflow((unsigned char)a, (unsigned char)b, &u) + 11LL * u;
    sum += 13 * __builtin_sub_overflow((unsigned char)a, (unsigned char)b, &u) + 17LL * u;
    sum += 19 * __builtin_mul_overflow((signed char)a, (signed char)b, &c) + 23LL * c;
    return sum;
}

static __attribute__((noinline)) long long bits(unsigned long long v)
{
    long long sum = 0;
    sum += __builtin_bswap16((unsigned short)v);
    sum += 3LL * __builtin_bswap32((unsigned)v);
    sum += 5 * (long long)__builtin_bswap64(v);
    sum += 7 * __builtin_popcountll(v) + 11 * __builtin_popcount((unsigned)v);
    if (v != 0) sum += 13 * __builtin_clzll(v) + 17 * __builtin_ctzll(v);
    if ((unsigned)v != 0) sum += 19 * __builtin_clz((unsigned)v) + 23 * __builtin_ctz((unsigned)v);
    // A count of leading zeros that is defined for zero
    sum += 29 * (v ? __builtin_clzll(v) : 64) + 31 * (v ? __builtin_ctzll(v) : 64);
    unsigned short narrow = (unsigned short)v;
    sum += 37 * (narrow ? __builtin_clz(narrow) - 16 : 16);
    return sum;
}

static __attribute__((noinline)) long long rotations(unsigned long long v, unsigned n)
{
    unsigned w = (unsigned)v;
    unsigned short h = (unsigned short)v;
    unsigned char c = (unsigned char)v;
    long long sum = 0;
    sum += (long long)((v << (n & 63)) | (v >> (-n & 63)));
    sum += 3 * (long long)((v >> (n & 63)) | (v << (-n & 63)));
    sum += 5LL * ((w << (n & 31)) | (w >> (-n & 31)));
    sum += 7LL * ((w >> (n & 31)) | (w << (-n & 31)));
    sum += 11LL * (unsigned short)((h << (n & 15)) | (h >> (-n & 15)));
    sum += 13LL * (unsigned char)((c << (n & 7)) | (c >> (-n & 7)));
    return sum;
}

static __attribute__((noinline)) long long extremes(long long a, long long b)
{
    unsigned long long ua = a, ub = b;
    int ia = (int)a, ib = (int)b;
    unsigned char ca = (unsigned char)a, cb = (unsigned char)b;
    short sa = (short)a, sb = (short)b;
    long long sum = 0;
    sum += a < b ? a : b;
    sum += 3 * (a > b ? a : b);
    sum += 5 * (long long)(ua < ub ? ua : ub);
    sum += 7 * (long long)(ua > ub ? ua : ub);
    sum += 11LL * (ia < ib ? ia : ib) + 13LL * (ia > ib ? ia : ib);
    sum += 17LL * (ca < cb ? ca : cb) + 19LL * (ca > cb ? ca : cb);
    sum += 23LL * (sa < sb ? sa : sb) + 29LL * (sa > sb ? sa : sb);
    sum += 31 * (a < 0 ? -a : a) + 37LL * (ia < 0 ? -ia : ia);
    // Saturating subtraction and addition, as a compiler recognizes them
    sum += 41 * (long long)(ua > ub ? ua - ub : 0);
    unsigned long long added = ua + ub;
    sum += 43 * (long long)(added < ua ? ~0ULL : added);
    return sum;
}

// Which of two values is the lesser, as -1, 0 or 1: a comparison function of a sort. clang 19 and later make one
// intrinsic of it (llvm.ucmp, llvm.scmp)
struct span { unsigned long long start, end; };

static __attribute__((noinline)) int order_spans(const struct span *a, const struct span *b)
{
    if (a->start < b->start) return -1;
    if (a->start > b->start) return 1;
    return 0;
}

static __attribute__((noinline)) long long orderings(long long a, long long b)
{
    unsigned long long ua = a, ub = b;
    int ia = (int)a, ib = (int)b;
    unsigned ja = (unsigned)a, jb = (unsigned)b;
    short sa = (short)a, sb = (short)b;
    unsigned char ca = (unsigned char)a, cb = (unsigned char)b;
    struct span x = { ua, 0 }, y = { ub, 0 };
    long long sum = order_spans(&x, &y);
    sum += 2 * ((a < b) ? -1 : (a > b));
    sum += 3 * ((ua < ub) ? -1 : (ua > ub));
    sum += 5 * ((ia > ib) - (ia < ib));
    sum += 7 * ((ja < jb) ? -1 : (ja > jb) ? 1 : 0);
    sum += 11 * ((sa < sb) ? -1 : (sa > sb));
    sum += 13 * ((ca < cb) ? -1 : (ca > cb));
    // The result as a narrower and as a wider integer than the comparison's own
    signed char narrow = (ua < ub) ? -1 : (ua > ub);
    sum += 17LL * narrow;
    long long wide = (ia < ib) ? -1LL : (long long)(ia > ib);
    sum += 19 * wide;
    return sum;
}

void run(void)
{
    static const int ints[] = { 0, 1, -1, 2147483647, -2147483647 - 1, 65536, -65536, 46341, 123456789 };
    for (unsigned i = 0; i < 9; i++)
        for (unsigned j = 0; j < 9; j++) emit(overflow32(ints[i], ints[j]));
    static const long long longs[] = { 0, 1, -1, 0x7FFFFFFFFFFFFFFFLL, -0x7FFFFFFFFFFFFFFFLL - 1, 1LL << 32, -(1LL << 32), 3037000500LL, 0x123456789ABCDEFLL };
    for (unsigned i = 0; i < 9; i++)
        for (unsigned j = 0; j < 9; j++) emit(overflow64(longs[i], longs[j]));
    static const short shorts[] = { 0, 1, -1, 32767, -32768, 255, 256, 181, -182, 127, -128 };
    for (unsigned i = 0; i < 11; i++)
        for (unsigned j = 0; j < 11; j++) emit(overflow_narrow(shorts[i], shorts[j]));
    unsigned long long v = 1;
    for (int i = 0; i < 70; i++) {
        emit(bits(v));
        emit(rotations(v, (unsigned)i));
        emit(extremes((long long)v, (long long)(v * 0x9E3779B97F4A7C15ULL)));
        v = v * 6364136223846793005ULL + (i < 3 ? 0 : 1442695040888963407ULL);
    }
    emit(bits(0));
    emit(rotations(0x8000000000000001ULL, 0));
    for (unsigned i = 0; i < 9; i++)
        for (unsigned j = 0; j < 9; j++) emit(orderings(longs[i], longs[j]));
    for (unsigned i = 0; i < 11; i++)
        for (unsigned j = 0; j < 11; j++) emit(orderings(shorts[i], shorts[j] * 257LL));
}
