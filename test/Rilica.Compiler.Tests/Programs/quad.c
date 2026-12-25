// Floating point of 128 bits (a long double where it is IEEE's binary128): arithmetic, rounding, comparisons,
// conversions, and what a C library asks of it.
extern void emit(long long value);

#ifdef __aarch64__
typedef long double quad;
#define Q(number) number##L
#define BUILTIN(name) __builtin_##name##l
#else
typedef __float128 quad;
#define Q(number) number##q
#define BUILTIN(name) __builtin_##name##f128
#endif
typedef unsigned __int128 u128;
typedef __int128 s128;

static __attribute__((noinline)) quad of_bits(unsigned long long high, unsigned long long low)
{
    union { u128 u; quad q; } bits = { ((u128)high << 64) | low };
    return bits.q;
}

// What is not a number is shown as that and no more: its sign and its payload are not the same everywhere
static __attribute__((noinline)) void show(quad value)
{
    union { quad q; u128 u; } bits = { value };
    if (value != value)
    {
        emit(-1);
        emit(-1);
        return;
    }

    emit((long long)(bits.u >> 64));
    emit((long long)bits.u);
}

static __attribute__((noinline)) quad add(quad a, quad b) { return a + b; }
static __attribute__((noinline)) quad subtract(quad a, quad b) { return a - b; }
static __attribute__((noinline)) quad multiply(quad a, quad b) { return a * b; }
static __attribute__((noinline)) quad divide(quad a, quad b) { return a / b; }
static __attribute__((noinline)) quad negate(quad a) { return -a; }
static __attribute__((noinline)) quad remainder_of(quad a, quad b) { return BUILTIN(fmod)(a, b); }
static __attribute__((noinline)) quad magnitude(quad a) { return BUILTIN(fabs)(a); }
static __attribute__((noinline)) quad with_sign(quad a, quad b) { return BUILTIN(copysign)(a, b); }
static __attribute__((noinline)) quad multiply_add(quad a, quad b, quad c) { return a * b + c; }

static __attribute__((noinline)) quad fused(quad a, quad b, quad c) { return BUILTIN(fma)(a, b, c); }
static __attribute__((noinline)) quad root(quad a) { return BUILTIN(sqrt)(a); }

// The compiler of the tests makes intrinsics of these, and for the host it then calls the functions of the host's
// own long double, which is another number. So the host's library is called by a pointer, which no compiler knows.
#if defined(__wasm__) || defined(__aarch64__)
#define ROUNDING(name) static __attribute__((noinline)) quad q_##name(quad a) { return BUILTIN(name)(a); }
#define EITHER(name) static __attribute__((noinline)) quad q_##name(quad a, quad b) { return BUILTIN(name)(a, b); }
#else
#define ROUNDING(name) \
    quad name##f128(quad); \
    static quad (*volatile p_##name)(quad) = name##f128; \
    static __attribute__((noinline)) quad q_##name(quad a) { return p_##name(a); }
#define EITHER(name) \
    quad name##f128(quad, quad); \
    static quad (*volatile p_##name)(quad, quad) = name##f128; \
    static __attribute__((noinline)) quad q_##name(quad a, quad b) { return p_##name(a, b); }
#endif

ROUNDING(floor) ROUNDING(ceil) ROUNDING(trunc) ROUNDING(round) ROUNDING(rint) ROUNDING(nearbyint) ROUNDING(roundeven)
EITHER(fmin) EITHER(fmax)

static __attribute__((noinline)) quad down(quad a) { return q_floor(a); }
static __attribute__((noinline)) quad up(quad a) { return q_ceil(a); }
static __attribute__((noinline)) quad cut(quad a) { return q_trunc(a); }
static __attribute__((noinline)) quad away(quad a) { return q_round(a); }
static __attribute__((noinline)) quad even(quad a) { return q_rint(a) + q_nearbyint(a) + q_roundeven(a); }
static __attribute__((noinline)) quad lesser(quad a, quad b) { return q_fmin(a, b); }
static __attribute__((noinline)) quad greater(quad a, quad b) { return q_fmax(a, b); }
static __attribute__((noinline)) quad scaled(quad a, int n) { return BUILTIN(ldexp)(a, n); }
static __attribute__((noinline)) long long to_even(quad a) { return BUILTIN(llrint)(a); }
static __attribute__((noinline)) long long to_away(quad a) { return BUILTIN(llround)(a); }
static __attribute__((noinline)) long long to_even_long(quad a) { return BUILTIN(lrint)(a); }
static __attribute__((noinline)) long long to_away_long(quad a) { return BUILTIN(lround)(a); }

static __attribute__((noinline)) long long classes(quad x)
{
    long long result = 0;
    result |= __builtin_isfpclass(x, 1) << 0 | __builtin_isfpclass(x, 2) << 1 | __builtin_isfpclass(x, 4) << 2 | __builtin_isfpclass(x, 8) << 3;
    result |= __builtin_isfpclass(x, 16) << 4 | __builtin_isfpclass(x, 32) << 5 | __builtin_isfpclass(x, 64) << 6 | __builtin_isfpclass(x, 128) << 7;
    result |= __builtin_isfpclass(x, 256) << 8 | __builtin_isfpclass(x, 512) << 9 | __builtin_isfpclass(x, 0x3f) << 10 | __builtin_isfpclass(x, 0x1b0) << 11;
    result |= __builtin_isnan(x) << 12 | (__builtin_isinf(x) != 0) << 13 | __builtin_isfinite(x) << 14 | __builtin_isnormal(x) << 15;
    return result + 100000 * __builtin_fpclassify(1, 2, 3, 4, 5, x);
}

static __attribute__((noinline)) long long compare(quad a, quad b)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b)
        + 64 * !(a < b) + 128 * !(a >= b) + 256 * (a != a) + 512 * !(a == b) + 1024 * !(a > b) + 2048 * !(a <= b)
        + 4096 * __builtin_islessgreater(a, b) + 8192 * __builtin_isunordered(a, b)
        + 16384 * !__builtin_islessgreater(a, b) + 32768 * !__builtin_isunordered(a, b);
}

static __attribute__((noinline)) quad from_double(double d) { return d; }
static __attribute__((noinline)) quad from_float(float f) { return f; }
static __attribute__((noinline)) quad from_int(int i) { return i; }
static __attribute__((noinline)) quad from_unsigned(unsigned u) { return u; }
static __attribute__((noinline)) quad from_long(long long l) { return l; }
static __attribute__((noinline)) quad from_unsigned_long(unsigned long long u) { return u; }
static __attribute__((noinline)) quad from_wide(s128 w) { return w; }
static __attribute__((noinline)) quad from_unsigned_wide(u128 w) { return w; }
static __attribute__((noinline)) quad from_short(short s, unsigned char c) { return (quad)s + (quad)c; }

static __attribute__((noinline)) long long double_bits(quad q)
{
    union { double d; long long l; } bits = { (double)q };
    return bits.l;
}

static __attribute__((noinline)) long long float_bits(quad q)
{
    union { float f; int i; } bits = { (float)q };
    return bits.i;
}

static __attribute__((noinline)) int to_int(quad q) { return (int)q; }
static __attribute__((noinline)) unsigned to_unsigned(quad q) { return (unsigned)q; }
static __attribute__((noinline)) long long to_long(quad q) { return (long long)q; }
static __attribute__((noinline)) unsigned long long to_unsigned_long(quad q) { return (unsigned long long)q; }
static __attribute__((noinline)) s128 to_wide(quad q) { return (s128)q; }
static __attribute__((noinline)) u128 to_unsigned_wide(quad q) { return (u128)q; }
static __attribute__((noinline)) short to_short(quad q) { return (short)q; }

// Variadic arguments: 16 bytes each, aligned as that, among arguments that are not
static __attribute__((noinline)) quad sum(int count, ...)
{
    __builtin_va_list list;
    __builtin_va_start(list, count);
    quad total = 0;
    for (int i = 0; i < count; i++)
    {
        total += __builtin_va_arg(list, quad);
        total += __builtin_va_arg(list, int);
    }

    __builtin_va_end(list);
    return total;
}

struct record
{
    char tag;
    quad value;
    double other;
};

static __attribute__((noinline)) struct record scale(struct record r, quad by)
{
    r.value *= by;
    r.other *= 2;
    r.tag++;
    return r;
}

// In memory from the start: a zero that is negative, and a number that is zero as a double and not as itself
static quad g_negative_zero = -Q(0.0);
static quad g_tiny = Q(0x1p-16400);
static volatile quad g_third = Q(1.0) / Q(3.0);
static const quad g_table[] = { Q(0.0), Q(1.0), -Q(2.5), Q(1e30), Q(1e-30), Q(0x1.fffffffffffffffffffffffffffp+16383) };

// Newton's iteration, as a library without a square root of its own would do it
static __attribute__((noinline)) quad square_root(quad x)
{
    quad guess = x > 1 ? x / 2 : 1;
    for (int i = 0; i < 200; i++)
    {
        quad next = (guess + x / guess) / 2;
        if (next == guess) break;
        guess = next;
    }

    return guess;
}

// The digits of a number, the way a printf does it: by ten, one digit at a time
static __attribute__((noinline)) long long digits(quad x, int count)
{
    long long result = 0;
    for (int i = 0; i < count; i++)
    {
        int digit = (int)x;
        result = result * 10 + digit;
        x = (x - digit) * 10;
    }

    return result;
}

void run(void)
{
    quad zero = 0;
    quad infinity = BUILTIN(inf)();
    quad nan = zero / zero;
    quad largest = g_table[5];
    quad smallest = of_bits(0, 1);                    // the least number above zero
    quad least_normal = of_bits(0x0001000000000000, 0);
    quad one = 1;
    quad epsilon = of_bits(0x3f8f000000000000, 0);    // 2^-112: the last place of one

    quad values[] =
    {
        Q(0.0), -Q(0.0), Q(1.0), -Q(1.0), Q(1.5), Q(0.1), -Q(123456789.125), Q(1e40), -Q(1e-40), largest, -largest, smallest, least_normal,
        infinity, -infinity, g_third, epsilon, g_tiny,
    };
    const int count = sizeof(values) / sizeof(values[0]);

    for (int i = 0; i < count; i++)
    {
        for (int j = 0; j < count; j++)
        {
            emit(compare(values[i], values[j]));
            show(add(values[i], values[j]));
            show(subtract(values[i], values[j]));
            show(multiply(values[i], values[j]));
            show(divide(values[i], values[j]));
            show(remainder_of(values[i], values[j]));
            show(with_sign(values[i], values[j]));
        }

        show(negate(values[i]));
        show(magnitude(values[i]));
        show(root(values[i]));
        show(scaled(values[i], 77));
        show(scaled(values[i], -16300));
        show(scaled(values[i], 16300));
        emit(classes(values[i]));
        show(fused(values[i], g_third, epsilon));
        show(fused(values[i], values[(i + 5) % count], values[(i + 11) % count]));
        if (values[i] != values[(i + 3) % count])
        {
            show(lesser(values[i], values[(i + 3) % count]));
            show(greater(values[i], values[(i + 3) % count]));
        }

        show(multiply_add(values[i], g_third, one));
        emit(double_bits(values[i]));
        emit(float_bits(values[i]));
    }

    emit(compare(nan, one));
    emit(compare(one, nan));
    emit(compare(nan, nan));
    emit(compare(nan, infinity));
    show(add(nan, one));
    show(multiply(infinity, zero));
    show(subtract(infinity, infinity));
    show(divide(infinity, infinity));
    show(remainder_of(one, zero));
    show(remainder_of(infinity, one));
    show(magnitude(negate(nan)));
    emit(double_bits(nan) != double_bits(nan) ? 1 : (double)nan != (double)nan);

    // Rounding to the nearest, and to the even one of two that are as near
    show(add(one, epsilon / 2));                          // a tie: stays one
    show(add(one + epsilon, epsilon / 2));                // a tie: up to the even
    show(add(one, epsilon / 2 + epsilon / 1024));         // above the tie
    show(add(one, epsilon / 2 - epsilon / 1024));         // below it
    show(subtract(one, epsilon / 4));                     // exact, below one
    show(subtract(one, epsilon / 8));                     // a tie below one
    show(multiply(one + epsilon, one + epsilon));
    show(multiply(g_third, 3));
    show(divide(one, 3));
    show(divide(2, 3));
    show(divide(one, 10));
    show(divide(largest, Q(0.5)));                          // beyond the largest
    show(multiply(largest, one + epsilon));
    show(add(largest, largest));
    show(add(largest, largest * epsilon / 4));            // a tie at the largest: to infinity
    show(add(largest, largest * epsilon / 8));

    // Below the least normal number: fewer digits, rounded as the others are
    show(divide(least_normal, 2));
    show(divide(least_normal, 3));
    show(divide(smallest, 2));                            // a tie: to zero
    show(divide(smallest * 3, 2));                        // a tie: to two
    show(multiply(smallest, Q(0.75)));
    show(multiply(least_normal, one - epsilon));
    show(subtract(least_normal, smallest));
    show(add(least_normal - smallest, smallest));
    show(multiply(g_tiny, g_tiny));
    show(multiply(-g_tiny, g_tiny));
    show(divide(g_tiny, largest));
    show(g_negative_zero);
    show(add(g_negative_zero, g_negative_zero));
    show(add(g_negative_zero, zero));
    show(subtract(one, one));
    show(subtract(-one, -one));
    show(multiply(g_negative_zero, one));
    show(multiply_add(one + epsilon, one - epsilon, -one));

    // A remainder is exact, however far apart the two are
    show(remainder_of(Q(1e40), 3));
    show(remainder_of(-Q(1e40), 7));
    show(remainder_of(largest, 10));
    show(remainder_of(Q(5.5), -2));
    show(remainder_of(g_third, Q(1e-30)));
    show(remainder_of(smallest * 5, smallest * 3));
    show(remainder_of(one, largest));

    // Conversions
    show(from_double(0.1));
    show(from_double(-4.9e-324));
    show(from_double(1.7976931348623157e308));
    show(from_double(-0.0));
    show(from_double(1.0 / zero == 0 ? 0 : (double)infinity));
    show(from_double((double)nan));
    show(from_float(0.1f));
    show(from_float(-1.4e-45f));
    show(from_float(3.4028235e38f));
    show(from_int(0));
    show(from_int(-2147483647 - 1));
    show(from_int(123456789));
    show(from_unsigned(4000000000u));
    show(from_long(-9223372036854775807LL - 1));
    show(from_long(9223372036854775807LL));
    show(from_long(-1));
    show(from_unsigned_long(18446744073709551615ULL));
    show(from_unsigned_long(1ULL << 63));
    show(from_wide(((s128)1 << 126) + 1));                // more digits than there is room for: rounded
    show(from_wide(-(((s128)1 << 126) + ((s128)1 << 13))));
    show(from_wide(-(((s128)1 << 126) + ((s128)3 << 12))));
    show(from_wide(-1));
    show(from_wide((s128)1 << 100));
    show(from_unsigned_wide(~(u128)0));
    show(from_unsigned_wide(((u128)1 << 127) | ((u128)1 << 14)));
    show(from_unsigned_wide(0));
    show(from_short(-12345, 200));

    emit(double_bits(g_third));
    emit(double_bits(one + from_double(0x1p-53)));                       // a tie between two doubles
    emit(double_bits(one + from_double(0x1p-53) + epsilon));             // above it
    emit(double_bits(one + from_double(0x1p-52) + from_double(0x1p-53))); // a tie: up to the even
    emit(double_bits(from_double(0x1p-1074) / 2));                       // a tie: to zero
    emit(double_bits(from_double(0x1p-1074) * Q(0.75)));
    emit(double_bits(from_double(0x1p-1022) * (one - epsilon)));
    emit(double_bits(from_double(1.7976931348623157e308) * (one + from_double(0x1p-54))));  // a tie: to infinity
    emit(double_bits(from_double(1.7976931348623157e308) * (one + from_double(0x1p-55))));
    emit(float_bits(g_third));
    emit(float_bits(one + from_double(0x1p-24) + from_double(0x1p-60))); // above a tie that a double would round to
    emit(float_bits(one + from_double(0x1p-24)));
    emit(float_bits(from_double(0x1p-149) * Q(0.5)));
    emit(float_bits(from_double(0x1p-149) * Q(1.5)));
    emit(float_bits(Q(1e39)));
    emit(float_bits(-Q(1e-50)));

    static const quad to_integers[] =
    {
        Q(0.0), -Q(0.0), Q(0.99), -Q(0.99), Q(1.5), -Q(1.5), Q(2147483647.75), -Q(2147483648.75), Q(32767.99), -Q(32768.5), Q(1e-4000), Q(123456789.987654321),
    };
    for (unsigned i = 0; i < sizeof(to_integers) / sizeof(to_integers[0]); i++)
    {
        emit(to_int(to_integers[i]));
        emit(to_long(to_integers[i]));
        emit(to_short(to_integers[i]));
        emit((long long)(to_wide(to_integers[i]) >> 64) + (long long)to_wide(to_integers[i]));
    }

    emit(to_unsigned(Q(4294967295.5)));
    emit(to_long(Q(9223372036854775807.0)));
    emit(to_long(-Q(9223372036854775808.0)));
    emit(to_long(-Q(9223372036854775808.9)));
    emit((long long)to_unsigned_long(Q(18446744073709551615.5)));
    emit((long long)to_unsigned_long(Q(9223372036854775808.0)));
    emit((long long)(to_wide(-Q(1e38)) >> 64));
    emit((long long)to_wide(-Q(1e38)));
    emit((long long)(to_wide(Q(0x1p126) + Q(0x1p20)) >> 64));
    emit((long long)to_wide(Q(0x1p126) + Q(0x1p20)));
    emit((long long)(to_unsigned_wide(Q(0x1p127) + Q(0x1p64)) >> 64));
    emit((long long)to_unsigned_wide(Q(0x1p127) + Q(0x1p64)));
    emit((long long)(to_unsigned_wide(Q(3.4e38)) >> 64));
    emit((long long)to_unsigned_wide(Q(3.4e38)));

    // To an integer, each way there is
    static const quad to_round[] =
    {
        Q(0.0), -Q(0.0), Q(0.25), -Q(0.25), Q(0.5), -Q(0.5), Q(0.75), -Q(0.75), Q(1.5), -Q(1.5), Q(2.5), -Q(2.5), Q(3.5), Q(1e20) + Q(0.5), -Q(1e20) - Q(1.5), Q(0x1p112) + 1,
        Q(0x1p111) + Q(0.5), -(Q(0x1p111) + Q(1.5)), Q(0x1p-16400), -Q(0x1p-16400), Q(123456789.5), Q(4611686018427387904.5), -Q(4611686018427387905.5),
    };
    for (unsigned i = 0; i < sizeof(to_round) / sizeof(to_round[0]); i++)
    {
        show(down(to_round[i]));
        show(up(to_round[i]));
        show(cut(to_round[i]));
        show(away(to_round[i]));
        show(even(to_round[i]));
        if (to_round[i] < Q(0x1p62) && to_round[i] > -Q(0x1p62))
        {
            emit(to_even(to_round[i]));
            emit(to_away(to_round[i]));
        }

        if (to_round[i] < Q(0x1p30) && to_round[i] > -Q(0x1p30))
        {
            emit(to_even_long(to_round[i]));
            emit(to_away_long(to_round[i]));
        }
    }

    show(down(infinity));
    show(away(-infinity));
    show(root(-one));
    show(root(nan));
    show(root(4));
    show(root(of_bits(0x3fff000000000000, 1)));
    show(root(one - epsilon / 2));
    show(lesser(nan, one));
    show(greater(one, nan));
    show(scaled(one, -16494));
    show(scaled(one, -16495));
    show(scaled(one + epsilon, -16494));
    show(scaled(3, -16495));
    show(scaled(largest, 1));
    show(scaled(nan, 5));
    emit(classes(nan));
    show(fused(one + epsilon, one + epsilon, -(one + 2 * epsilon)));    // what a product rounded first loses
    show(fused(infinity, one, -infinity));
    show(fused(largest, 2, -infinity));
    show(fused(zero, -one, zero));
    show(fused(largest, largest, -largest));
    show(fused(smallest, smallest, one));
    show(fused(smallest, -smallest, smallest));

    // Arguments, structures, memory
    show(sum(3, Q(1.5), 10, g_third, -20, Q(1e20), 30));
    show(sum(0));
    struct record first = { 'a', Q(2.5), 0.5 };
    struct record second = scale(first, g_third);
    emit(second.tag);
    show(second.value);
    emit((long long)(second.other * 1000));
    quad copies[4];
    for (int i = 0; i < 4; i++) copies[i] = g_table[i + 1] * (i + 1);
    for (int i = 0; i < 4; i++) show(copies[3 - i]);
    g_third = g_third * 3;
    show(g_third);

    // What a library does with them
    show(square_root(2));
    show(square_root(Q(1e-40)));
    show(square_root(largest));
    emit(digits(Q(3.14159265358979323846264338327950288), 18));
    emit(digits(square_root(2) * square_root(2), 18));
    quad factorial = 1;
    for (int i = 1; i <= 30; i++) factorial *= i;
    show(factorial);
    emit((long long)(factorial / Q(1e15) / Q(1e3)));
    quad harmonic = 0;
    for (int i = 1; i <= 1000; i++) harmonic += one / i;
    show(harmonic);
    quad select = harmonic > 7 ? harmonic : -harmonic;
    show(select);
}
