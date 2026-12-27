// Integers of 128 bits.
extern void emit(long long value);

typedef __builtin_va_list va_list;
#define va_start(list, last) __builtin_va_start(list, last)
#define va_arg(list, type) __builtin_va_arg(list, type)
#define va_end(list) __builtin_va_end(list)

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

// (what the optimizer makes intrinsics of)
static __attribute__((noinline)) u128 ends(s128 a, s128 b, u128 c, u128 d)
{
    s128 greater = a > b ? a : b, less = a < b ? a : b, size = a < 0 ? -a : a;
    u128 most = c > d ? c : d, least = c < d ? c : d;
    return (u128)greater * 3 + (u128)less * 5 + (u128)size * 7 + most * 11 + least * 13;
}

static __attribute__((noinline)) unsigned long long high_product(unsigned long long a, unsigned long long b)
{
    return (unsigned long long)(((u128)a * b) >> 64);
}

static __attribute__((noinline)) long long signed_high(long long a, long long b)
{
    return (long long)(((s128)a * b) >> 64);
}

// Arithmetic that says whether its result fits: of 128 bits, and of the 65 that the exact result of operands of
// 64 bits with different signs has (a time in seconds as a count of nanoseconds without a sign, as a C library does)
static __attribute__((noinline)) long long checked(s128 a, s128 b, u128 c, u128 d)
{
    s128 r;
    u128 u;
    long long flags = 0;
    flags |= __builtin_add_overflow(a, b, &r) ? 1 : 0;
    flags |= __builtin_sub_overflow(a, b, &r) ? 2 : 0;
    flags |= __builtin_mul_overflow(a, b, &r) ? 4 : 0;
    flags |= __builtin_add_overflow(c, d, &u) ? 8 : 0;
    flags |= __builtin_sub_overflow(c, d, &u) ? 16 : 0;
    flags |= __builtin_mul_overflow(c, d, &u) ? 32 : 0;
    if (!__builtin_mul_overflow(a, b, &r)) flags ^= (long long)r << 8;
    if (!__builtin_add_overflow(c, d, &u)) flags ^= (long long)(u >> 61) << 8;
    return flags;
}

static __attribute__((noinline)) long long nanoseconds_of(long long seconds, long long nanoseconds)
{
    unsigned long long result;
    if (__builtin_mul_overflow(seconds, 1000000000, &result) || __builtin_add_overflow(result, nanoseconds, &result)) return -1;
    return (long long)(result >> 1);
}

// Among a variable number of arguments, one of 128 bits is aligned as it is in memory: to 16 bytes.
static __attribute__((noinline)) long long sum_of(const char *kinds, ...)
{
    va_list list;
    va_start(list, kinds);
    long long sum = 0;
    for (; *kinds; kinds++) {
        switch (*kinds) {
        case 'i': sum = sum * 3 + va_arg(list, int); break;
        case 'l': sum = sum * 3 + va_arg(list, long long); break;
        case 'x': { s128 x = va_arg(list, s128); sum = sum * 3 + (long long)(x >> 64) * 5 + (long long)x; break; }
        }
    }
    va_end(list);
    return sum;
}

void run(void)
{
    s128 most = (s128)(((u128)1 << 127) - 1);
    emit(checked(5, 7, 5, 7));
    emit(checked(most, 1, (u128)-1, 1));
    emit(checked(-most - 1, 1, 0, 1));
    emit(checked(-most - 1, -1, (u128)1 << 64, (u128)1 << 64));
    emit(checked((s128)1 << 63, (s128)1 << 63, (u128)1 << 63, (u128)1 << 64));
    emit(checked(-((s128)1 << 64), (s128)1 << 63, ((u128)1 << 127) + 5, ((u128)1 << 127) - 5));
    emit(nanoseconds_of(1766451723, 999999999));
    emit(nanoseconds_of(-1, 0));
    emit(nanoseconds_of(1, -5));
    emit(nanoseconds_of(18446744073, 709551615));
    emit(nanoseconds_of(18446744073, 709551616));
    emit(nanoseconds_of(0x7FFFFFFFFFFFFFFFLL, 0));

    u128 a = ((u128)0x0123456789ABCDEFULL << 64) | 0xFEDCBA9876543210ULL;
    u128 b = ((u128)0x1111111122222222ULL << 64) | 0x3333333344444444ULL;
    for (int shift = 0; shift < 128; shift += 13) show(mix(a, b, shift));
    show(udivide(a, b));
    show(udivide(a, 12345));
    show((u128)divide(-(s128)a, 1000000007));
    show((u128)divide((s128)a, -(s128)3));
    emit(order(-1, 1, (u128)-1, 1));
    emit(order((s128)a, (s128)a, a, b));
    show(ends(-(s128)a, (s128)b, a, b));
    show(ends((s128)b, -(s128)1, b, ~a));
    show(ends((s128)1 << 100, (s128)1 << 36, (u128)1 << 127, (u128)1 << 64));
    emit((long long)high_product(0xFFFFFFFFFFFFFFFFULL, 0xFFFFFFFFFFFFFFFFULL));
    emit((long long)high_product(0x123456789ULL, 0xABCDEF0123456789ULL));
    emit(signed_high(-5, 1LL << 62));
    emit(signed_high(0x7FFFFFFFFFFFFFFFLL, 0x7FFFFFFFFFFFFFFFLL));
    s128 narrow = (signed char)-3;
    show((u128)narrow);
    show((u128)(s128)(int)0x80000000);
    show((u128)(unsigned)0x80000000);

    s128 wide = ((s128)77 << 64) | 5;
    emit(sum_of("lxil", 9LL, wide, 4, -9LL));
    emit(sum_of("ix", 1, wide));
    emit(sum_of("x", wide));
}
