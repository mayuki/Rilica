// Integers of 128 bits.
extern void emit(long long value);

typedef unsigned __int128 u128;
typedef __int128 s128;

static __attribute__((noinline)) void show(u128 value)
{
    emit((long long)(value >> 64));
    emit((long long)value);
}

static __attribute__((noinline)) u128 mix(u128 a, u128 b, int shift)
{
    u128 result = a * b + (a ^ b);
    result += a << shift;
    result ^= b >> shift;
    result -= (a & b) | (a >> 3);
    return result;
}

static __attribute__((noinline)) s128 divide(s128 a, s128 b) { return b == 0 ? 0 : a / b * 7 + a % b; }
static __attribute__((noinline)) u128 udivide(u128 a, u128 b) { return b == 0 ? 0 : a / b * 7 + a % b; }

static __attribute__((noinline)) int order(s128 a, s128 b, u128 c, u128 d)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a == b) + 16 * (c < d) + 32 * (c >= d) + 64 * (c != d);
}

static __attribute__((noinline)) unsigned long long high_product(unsigned long long a, unsigned long long b)
{
    return (unsigned long long)(((u128)a * b) >> 64);
}

static __attribute__((noinline)) long long signed_high(long long a, long long b)
{
    return (long long)(((s128)a * b) >> 64);
}

void run(void)
{
    u128 a = ((u128)0x0123456789ABCDEFULL << 64) | 0xFEDCBA9876543210ULL;
    u128 b = ((u128)0x1111111122222222ULL << 64) | 0x3333333344444444ULL;
    for (int shift = 0; shift < 128; shift += 13) show(mix(a, b, shift));
    show(udivide(a, b));
    show(udivide(a, 12345));
    show((u128)divide(-(s128)a, 1000000007));
    show((u128)divide((s128)a, -(s128)3));
    emit(order(-1, 1, (u128)-1, 1));
    emit(order((s128)a, (s128)a, a, b));
    emit((long long)high_product(0xFFFFFFFFFFFFFFFFULL, 0xFFFFFFFFFFFFFFFFULL));
    emit((long long)high_product(0x123456789ULL, 0xABCDEF0123456789ULL));
    emit(signed_high(-5, 1LL << 62));
    emit(signed_high(0x7FFFFFFFFFFFFFFFLL, 0x7FFFFFFFFFFFFFFFLL));
    s128 narrow = (signed char)-3;
    show((u128)narrow);
    show((u128)(s128)(int)0x80000000);
    show((u128)(unsigned)0x80000000);
}
