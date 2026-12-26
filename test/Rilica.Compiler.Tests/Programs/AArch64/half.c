// Floating point of 16 bits (_Float16) by itself, in vectors of any length and in memory, against the same computed exactly with
// integers of 128 bits and rounded once. `failures` tells the names of what is computed wrong. On an AArch64 machine it finds
// nothing either, which is how the right-hand sides were checked:
//
//   clang --target=aarch64-linux-gnu -march=armv8.2-a+fp16 -ffp-contract=off -O2 -static -DMAIN half.c -fuse-ld=lld -lm && qemu-aarch64 a.out
#include <stdint.h>

typedef __int128 wide;
typedef _Float16 h1;
typedef h1 h4 __attribute__((vector_size(8)));
typedef h1 h8 __attribute__((vector_size(16)));
typedef h1 h16 __attribute__((vector_size(32)));
typedef h1 h32 __attribute__((vector_size(64)));

void *memcpy(void *restrict to, const void *restrict from, __SIZE_TYPE__ size);
void *memset(void *to, int value, __SIZE_TYPE__ size);
int memcmp(const void *a, const void *b, __SIZE_TYPE__ size);

// ---- What the operations are given ----

static uint64_t state;

static uint64_t next(void)
{
    state = state * 6364136223846793005u + 1442695040888963407u;
    return (state ^ state >> 29) >> 8;
}

/// The bits of a number of either sign: of any size, small ones, some between them, the ends, infinite, and what is none.
static uint16_t half_bits(void)
{
    static const uint16_t some[] = { 0, 1, 2, 0x3FF, 0x400, 0x401, 0x3BFF, 0x3C00, 0x3C01, 0x3800, 0x3E00, 0x4100, 0x7BFF, 0x7BFE, 0x7C00, 0x7E00 };
    uint64_t any = next();
    uint16_t bits = any >> 8 & 0x7FFF;
    bits = any % 5 == 0 ? some[bits & 15] : any % 5 == 1 ? 0x3000 + (bits & 0x1FFF) : any % 5 == 2 ? bits & 0x7FF : bits;
    return (bits > 0x7C00 ? 0x7E00 : bits) | (any >> 40 & 1) << 15;
}

// ---- What is right ----

static int is_none(uint16_t bits) { return (bits & 0x7FFF) > 0x7C00; }
static int is_infinite(uint16_t bits) { return (bits & 0x7FFF) == 0x7C00; }
static int is_negative(uint16_t bits) { return bits >> 15; }

/// A number, which is finite, in units of 2^-24.
static wide units(uint16_t bits)
{
    int exponent = bits >> 10 & 31;
    wide size = exponent ? (wide)(bits & 0x3FF | 0x400) << (exponent - 1) : bits & 0x3FF;
    return is_negative(bits) ? -size : size;
}

/// The bits of the half next to `value` * 2^-places, of two as near the one whose last digit is even. Zero has the sign given.
static uint16_t nearest(wide value, int places, int negative)
{
    if (value) negative = value < 0;
    unsigned __int128 size = value < 0 ? -(unsigned __int128)value : (unsigned __int128)value;
    int length = 0;
    while (length < 128 && size >> length) length++;

    // (eleven digits, or as many as there are above 2^-24)
    int dropped = length - 11 > places - 24 ? length - 11 : places - 24, exponent = dropped - (places - 24);
    if (!size || dropped > 127) return negative << 15;
    unsigned __int128 digits = dropped > 0 ? size >> dropped : size << -dropped;
    unsigned __int128 rest = dropped > 0 ? size - (digits << dropped) : 0, middle = dropped > 0 ? (unsigned __int128)1 << (dropped - 1) : 1;
    if (rest > middle || (rest == middle && dropped > 0 && digits & 1)) digits++;
    uint64_t bits = ((uint64_t)exponent << 10) + (uint64_t)digits;
    return (bits >= 0x7C00 ? 0x7C00 : bits) | negative << 15;
}

#define NONE 0x7E00
#define INFINITE 0x7C00

static uint16_t sum_of(uint16_t a, uint16_t b)
{
    if (is_none(a) || is_none(b) || (is_infinite(a) && is_infinite(b) && a != b)) return NONE;
    return is_infinite(a) ? a : is_infinite(b) ? b : nearest(units(a) + units(b), 24, is_negative(a) && is_negative(b));
}

/// A product and a sum, rounded once.
static uint16_t product_and_sum(uint16_t a, uint16_t b, uint16_t c)
{
    int negative = is_negative(a ^ b);
    if (is_none(a) || is_none(b) || is_none(c)) return NONE;
    if (is_infinite(a) || is_infinite(b))
    {
        uint16_t product = INFINITE | negative << 15;
        return !(a & 0x7FFF) || !(b & 0x7FFF) || (is_infinite(c) && c != product) ? NONE : product;
    }
    return is_infinite(c) ? c : nearest(units(a) * units(b) + (units(c) << 24), 48, negative && is_negative(c));
}
static uint16_t product_of(uint16_t a, uint16_t b) { return product_and_sum(a, b, is_negative(a ^ b) << 15); }

static uint16_t quotient_of(uint16_t a, uint16_t b)
{
    int negative = is_negative(a ^ b);
    if (is_none(a) || is_none(b) || (is_infinite(a) && is_infinite(b)) || !((a | b) & 0x7FFF)) return NONE;
    if (is_infinite(a) || !(b & 0x7FFF)) return INFINITE | negative << 15;
    if (is_infinite(b)) return negative << 15;

    // (one more digit where there is a rest says that the quotient is more than what is there of it)
    wide size = units(a & 0x7FFF) << 80, by = units(b & 0x7FFF), made = size / by * 2 + !!(size % by);
    return nearest(negative ? -made : made, 81, negative);
}

static uint16_t rest_of(uint16_t a, uint16_t b)
{
    if (is_none(a) || is_none(b) || is_infinite(a) || !(b & 0x7FFF)) return NONE;
    return is_infinite(b) ? a : nearest(units(a) % units(b & 0x7FFF), 24, is_negative(a));
}

static uint16_t root_of(uint16_t a)
{
    if (is_none(a) || (is_negative(a) && a != 0x8000)) return NONE;
    if (is_infinite(a) || !(a & 0x7FFF)) return a;
    unsigned __int128 size = (unsigned __int128)units(a) << 80, root = 0;
    for (int bit = 62; bit >= 0; bit--) if ((root | (unsigned __int128)1 << bit) * (root | (unsigned __int128)1 << bit) <= size) root |= (unsigned __int128)1 << bit;
    return nearest(root * 2 + (root * root != size), 53, 0);
}

/// The integer next to a number: towards zero (z), the least (m) or the greatest (p), or the nearest one, of two the even
/// one (n) or the one away from zero (a).
static uint16_t whole(uint16_t a, char way)
{
    if (is_none(a) || is_infinite(a)) return a;
    wide size = units(a & 0x7FFF), integer = size >> 24, rest = size - (integer << 24), half = 1 << 23;
    int more = way == 'm' ? is_negative(a) && rest : way == 'p' ? !is_negative(a) && rest : way == 'a' ? rest >= half
        : way == 'n' ? rest > half || (rest == half && integer & 1) : 0;
    return nearest(integer + more, 0, 0) | (a & 0x8000);
}

/// -1, 0 or 1 as the first is less than the second, equal or greater, and 2 where one is no number.
static int compared(uint16_t a, uint16_t b)
{
    if (is_none(a) || is_none(b)) return 2;
    wide x = is_infinite(a) ? is_negative(a) ? -((wide)1 << 60) : (wide)1 << 60 : units(a), y = is_infinite(b) ? is_negative(b) ? -((wide)1 << 60) : (wide)1 << 60 : units(b);
    return x < y ? -1 : x > y;
}

/// The greater of two and the lesser, where one that is no number is left out.
static uint16_t greater(uint16_t a, uint16_t b) { return is_none(a) ? b : is_none(b) ? a : compared(a, b) == 0 ? a & b : compared(a, b) > 0 ? a : b; }
static uint16_t lesser(uint16_t a, uint16_t b) { return is_none(a) ? b : is_none(b) ? a : compared(a, b) == 0 ? a | b : compared(a, b) < 0 ? a : b; }

/// The bits of a float or a double, whatever a half is: its own digits.
static uint64_t extended(uint16_t a, int digits, int bias, int all)
{
    uint64_t sign = (uint64_t)is_negative(a) << (all - 1), top = (uint64_t)(2 * bias + 1) << digits;
    if (is_none(a) || is_infinite(a)) return sign | top | (uint64_t)(a & 0x3FF) << (digits - 10);
    uint64_t size = units(a & 0x7FFF);
    if (!size) return sign;
    int length = 64 - __builtin_clzll(size);
    return sign | (uint64_t)(bias - 24 + length - 1) << digits | (digits >= length - 1 ? size << (digits - length + 1) : size >> (length - 1 - digits)) & (((uint64_t)1 << digits) - 1);
}

/// The half next to a double, given by its bits.
static uint16_t cut(uint64_t bits)
{
    int negative = bits >> 63, exponent = bits >> 52 & 2047;
    uint64_t digits = bits & 0xFFFFFFFFFFFFF;
    if (exponent == 2047) return digits ? NONE : INFINITE | negative << 15;
    if (exponent < 1023 - 30) return negative << 15;
    if (exponent > 1023 + 17) return INFINITE | negative << 15;
    wide size = digits | 1ull << 52;
    return nearest(negative ? -size : size, 52 + 1023 - exponent, negative);
}

// ---- What is tested ----

/// Something computed of three vectors of halves, or of the bytes of others, and the same one element after the other.
struct test
{
    const char *name;
    void (*made)(void *result, const void *a, const void *b, const void *c);
    void (*right)(void *result, const void *a, const void *b, const void *c);
    int size, operands, result;
};

/// Halves; those of which the size is less than 128 or 2^15, or that are not negative as well; numbers between two halves;
/// bytes of any value. Results of any other kind are compared by their bytes.
enum { HALVES, BELOW_7, BELOW_15, POSITIVE_BELOW_8, POSITIVE_BELOW_16, SINGLES, DOUBLES, BYTES, EXACT };

#define FUNCTIONS(name, result, R, one, A, call, expected) \
    static void made_##name(void *to, const void *x, const void *y, const void *z) \
    { \
        one a, b, c; \
        memcpy(&a, x, sizeof a), memcpy(&b, y, sizeof b), memcpy(&c, z, sizeof c); \
        result made = call; \
        memcpy(to, &made, sizeof made); \
    } \
    static void right_##name(void *to, const void *x, const void *y, const void *z) \
    { \
        const A *a = x, *b = y, *c = z; R *r = to; \
        for (int i = 0; i < (int)(sizeof(result) / sizeof(R)); i++) r[i] = expected; \
    }
#define ENTRY(name, result, R, one, A, operands, kind) { #name, made_##name, right_##name, sizeof(result), operands, kind },

#define SAME(name, call, expected) \
    TEST(name##_1, h1, uint16_t, h1, uint16_t, call, expected, HALVES, HALVES) TEST(name##_4, h4, uint16_t, h4, uint16_t, call, expected, HALVES, HALVES) \
    TEST(name##_8, h8, uint16_t, h8, uint16_t, call, expected, HALVES, HALVES) TEST(name##_16, h16, uint16_t, h16, uint16_t, call, expected, HALVES, HALVES) \
    TEST(name##_32, h32, uint16_t, h32, uint16_t, call, expected, HALVES, HALVES)

/// By how two numbers compare: a truth value for one, and all ones or zeros for each element of a vector.
#define COMPARED(name, op, holds) \
    TEST(name##_1, char, char, h1, uint16_t, a op b, holds, HALVES, EXACT) \
    TEST(name##_4, S4, int16_t, h4, uint16_t, a op b, -(holds), HALVES, EXACT) \
    TEST(name##_8, S8, int16_t, h8, uint16_t, a op b, -(holds), HALVES, EXACT) \
    TEST(name##_32, S32, int16_t, h32, uint16_t, a op b, -(holds), HALVES, EXACT) \
    TEST(name##_select_1, h1, uint16_t, h1, uint16_t, a op b ? c : a, holds ? c[i] : a[i], HALVES, HALVES) \
    TEST(name##_select_8, h8, uint16_t, h8, uint16_t, (h8)(((a op b) & (S8)c) | (~(a op b) & (S8)a)), holds ? c[i] : a[i], HALVES, HALVES)

#define VECTOR(element, count) element##count
#define VECTORS(name, type) \
    typedef type name##4 __attribute__((vector_size(4 * sizeof(type)))); \
    typedef type name##8 __attribute__((vector_size(8 * sizeof(type)))); \
    typedef type name##32 __attribute__((vector_size(32 * sizeof(type))));
VECTORS(B, int8_t) VECTORS(UB, uint8_t) VECTORS(S, int16_t) VECTORS(US, uint16_t) VECTORS(I, int32_t) VECTORS(UI, uint32_t)
VECTORS(L, int64_t) VECTORS(UL, uint64_t) VECTORS(F, float) VECTORS(D, double)

/// Halves as another type, and that as halves.
#define AS(name, vector, type, kind) \
    TEST(to_##name##_1, type, type, h1, uint16_t, (type)a, (type)(units(a[i]) / (1 << 24)), kind, EXACT) \
    TEST(to_##name##_4, vector##4, type, h4, uint16_t, __builtin_convertvector(a, vector##4), (type)(units(a[i]) / (1 << 24)), kind, EXACT) \
    TEST(to_##name##_8, vector##8, type, h8, uint16_t, __builtin_convertvector(a, vector##8), (type)(units(a[i]) / (1 << 24)), kind, EXACT) \
    TEST(to_##name##_32, vector##32, type, h32, uint16_t, __builtin_convertvector(a, vector##32), (type)(units(a[i]) / (1 << 24)), kind, EXACT)
#define FROM(name, vector, type, kind, expected) \
    TEST(from_##name##_1, h1, uint16_t, type, type, (h1)a, expected, kind, HALVES) \
    TEST(from_##name##_4, h4, uint16_t, vector##4, type, __builtin_convertvector(a, h4), expected, kind, HALVES) \
    TEST(from_##name##_8, h8, uint16_t, vector##8, type, __builtin_convertvector(a, h8), expected, kind, HALVES)

#define BITS_OF(type, integer, x) ({ type x_ = (x); integer bits_; memcpy(&bits_, &x_, sizeof bits_); bits_; })
#define SINGLE(x) extended(x, 23, 127, 32)
#define DOUBLE(x) extended(x, 52, 1023, 64)

/// A structure of four halves is passed in registers of floating point, one with an integer in others, and a large one in memory.
struct four { h1 x, y, z, w; };
struct mixed { h1 x; int n; h1 y; };
struct many { h1 at[24]; };
__attribute__((noinline)) static struct four turned(struct four of, h1 by) { return (struct four){ of.w, of.x * by, of.y, -of.z }; }
__attribute__((noinline)) static struct mixed exchanged(struct mixed of) { return (struct mixed){ of.y, of.n + 1, of.x }; }
__attribute__((noinline)) static struct many shifted(struct many of, int by)
{
    struct many made;
    for (int i = 0; i < 24; i++) made.at[i] = of.at[(i + by) % 24];
    return made;
}
__attribute__((noinline)) static h1 last(int count, ...)
{
    __builtin_va_list list;
    __builtin_va_start(list, count);
    h1 value = 0;
    for (int i = 0; i < count; i++) value = __builtin_va_arg(list, h1);
    __builtin_va_end(list);
    return value;
}

static volatile h1 kept;
static h1 constants[] = { 0, -0.0f16, 1, -2.5f16, 0x1p-24f16, 65504, __builtin_inff16(), 0.1f16 };
static h1 (*volatile function)(h1, h1);
__attribute__((noinline)) static h1 difference(h1 x, h1 y) { return x - y; }

static h1 through_memory(h1 x) { kept = x; return kept; }
static h1 by_address(h1 x, h1 y) { function = difference; return function(x, y); }
static h1 sum_of_all(h1 x, h1 y, h1 z) { h1 sum = 0; for (int i = 0; i < 9; i++) sum = i % 2 ? sum + x : i % 4 ? sum - y : sum + z; return sum; }
static uint16_t sum_of_nine(uint16_t x, uint16_t y, uint16_t z)
{
    uint16_t sum = 0;
    for (int i = 0; i < 9; i++) sum = sum_of(sum, i % 2 ? x : i % 4 ? y ^ 0x8000 : z);
    return sum;
}
static uint16_t sum_of_each(const uint16_t *of, int count, uint16_t start)
{
    for (int i = 0; i < count; i++) start = sum_of(start, of[i]);
    return start;
}
static uint16_t greatest_of(const uint16_t *of, int count)
{
    uint16_t most = of[0];
    for (int i = 1; i < count; i++) most = greater(most, of[i]);
    return most;
}

#define TESTS \
    SAME(add, a + b, sum_of(a[i], b[i])) SAME(subtract, a - b, sum_of(a[i], b[i] ^ 0x8000)) SAME(multiply, a * b, product_of(a[i], b[i])) \
    SAME(divide, a / b, quotient_of(a[i], b[i])) SAME(negate, -a, a[i] ^ 0x8000) SAME(sum, a + b - c, sum_of(sum_of(a[i], b[i]), c[i] ^ 0x8000)) \
    SAME(with_constant, (a + 0.1f16) * 3, product_of(sum_of(a[i], 0x2E66), 0x4200)) \
    SAME(absolute, __builtin_elementwise_abs(a), a[i] & 0x7FFF) SAME(root, __builtin_elementwise_sqrt(a), root_of(a[i])) \
    SAME(with_sign, __builtin_elementwise_copysign(a, b), (a[i] & 0x7FFF) | (b[i] & 0x8000)) \
    SAME(fused, __builtin_elementwise_fma(a, b, c), product_and_sum(a[i], b[i], c[i])) \
    SAME(near_fused, __builtin_elementwise_fma(a, b, -(a * b)), product_and_sum(a[i], b[i], product_of(a[i], b[i]) ^ 0x8000)) \
    SAME(cut, __builtin_elementwise_trunc(a), whole(a[i], 'z')) SAME(floor, __builtin_elementwise_floor(a), whole(a[i], 'm')) \
    SAME(ceiling, __builtin_elementwise_ceil(a), whole(a[i], 'p')) SAME(round, __builtin_elementwise_round(a), whole(a[i], 'a')) \
    SAME(even, __builtin_elementwise_roundeven(a), whole(a[i], 'n')) SAME(rint, __builtin_elementwise_rint(a), whole(a[i], 'n')) \
    SAME(nearby, __builtin_elementwise_nearbyint(a), whole(a[i], 'n')) \
    SAME(greater, __builtin_elementwise_max(a, b), greater(a[i], b[i])) SAME(lesser, __builtin_elementwise_min(a, b), lesser(a[i], b[i])) \
    COMPARED(less, <, (compared(a[i], b[i]) == -1)) COMPARED(at_most, <=, (compared(a[i], b[i]) <= 0)) COMPARED(equal, ==, (compared(a[i], b[i]) == 0)) \
    COMPARED(different, !=, (compared(a[i], b[i]) != 0)) COMPARED(more, >, (compared(a[i], b[i]) == 1)) COMPARED(at_least, >=, (compared(a[i], b[i]) + 1u < 3 && compared(a[i], b[i]) >= 0)) \
    TEST(rest, h1, uint16_t, h1, uint16_t, __builtin_fmodf16(a, b), rest_of(a[i], b[i]), HALVES, HALVES) \
    AS(i8, B, int8_t, BELOW_7) AS(u8, UB, uint8_t, POSITIVE_BELOW_8) AS(i16, S, int16_t, BELOW_15) AS(u16, US, uint16_t, POSITIVE_BELOW_16) \
    AS(i32, I, int32_t, BELOW_15) AS(u32, UI, uint32_t, POSITIVE_BELOW_16) AS(i64, L, int64_t, BELOW_15) AS(u64, UL, uint64_t, POSITIVE_BELOW_16) \
    TEST(to_i128, wide, wide, h1, uint16_t, (wide)a, units(a[i]) / (1 << 24), BELOW_15, EXACT) \
    FROM(i8, B, int8_t, BYTES, nearest(a[i], 0, 0)) FROM(u8, UB, uint8_t, BYTES, nearest(a[i], 0, 0)) FROM(i16, S, int16_t, BYTES, nearest(a[i], 0, 0)) \
    FROM(u16, US, uint16_t, BYTES, nearest(a[i], 0, 0)) FROM(i32, I, int32_t, BYTES, nearest(a[i], 0, 0)) FROM(u32, UI, uint32_t, BYTES, nearest(a[i], 0, 0)) \
    FROM(i64, L, int64_t, BYTES, nearest(a[i], 0, 0)) FROM(u64, UL, uint64_t, BYTES, nearest(a[i], 0, 0)) \
    TEST(from_i128, h1, uint16_t, wide, wide, (h1)a, nearest(a[i], 0, 0), BYTES, HALVES) \
    FROM(single, F, float, SINGLES, cut(BITS_OF(double, uint64_t, (double)a[i]))) FROM(double, D, double, DOUBLES, cut(BITS_OF(double, uint64_t, a[i]))) \
    TEST(to_single_1, float, uint32_t, h1, uint16_t, (float)a, SINGLE(a[i]), HALVES, EXACT) TEST(to_double_1, double, uint64_t, h1, uint16_t, (double)a, DOUBLE(a[i]), HALVES, EXACT) \
    TEST(to_single_4, F4, uint32_t, h4, uint16_t, __builtin_convertvector(a, F4), SINGLE(a[i]), HALVES, EXACT) \
    TEST(to_single_8, F8, uint32_t, h8, uint16_t, __builtin_convertvector(a, F8), SINGLE(a[i]), HALVES, EXACT) \
    TEST(to_double_4, D4, uint64_t, h4, uint16_t, __builtin_convertvector(a, D4), DOUBLE(a[i]), HALVES, EXACT) \
    TEST(to_double_32, D32, uint64_t, h32, uint16_t, __builtin_convertvector(a, D32), DOUBLE(a[i]), HALVES, EXACT) \
    TEST(to_quad, double, uint64_t, h1, uint16_t, (double)(long double)a, DOUBLE(a[i]), HALVES, EXACT) \
    TEST(from_quad, h1, uint16_t, h1, uint16_t, (h1)((long double)a + (long double)b * 0x1p-40L), nearest((units(a[i]) << 40) + units(b[i]), 64, is_negative(a[i]) && is_negative(b[i])), BELOW_15, HALVES) \
    TEST(is_none, char, char, h1, uint16_t, __builtin_isnan(a), is_none(a[i]), HALVES, EXACT) \
    TEST(is_finite, char, char, h1, uint16_t, __builtin_isfinite(a), !is_none(a[i]) && !is_infinite(a[i]), HALVES, EXACT) \
    TEST(is_normal, char, char, h1, uint16_t, __builtin_isnormal(a), (a[i] >> 10 & 31) % 31 != 0, HALVES, EXACT) \
    TEST(has_sign, char, char, h1, uint16_t, !!__builtin_signbit(a), a[i] >> 15, HALVES, EXACT) \
    TEST(is_subnormal, char, char, h1, uint16_t, __builtin_isfpclass(a, 0x90), (a[i] & 0x7C00) == 0 && a[i] & 0x3FF, HALVES, EXACT) \
    TEST(scaled, h1, uint16_t, h1, uint16_t, __builtin_ldexpf16(a, 12), product_of(a[i], 0x6C00), HALVES, HALVES) \
    TEST(memory, h1, uint16_t, h1, uint16_t, through_memory(a), a[i], HALVES, HALVES) TEST(address, h1, uint16_t, h1, uint16_t, by_address(a, b), sum_of(a[i], b[i] ^ 0x8000), HALVES, HALVES) \
    TEST(loop, h1, uint16_t, h1, uint16_t, sum_of_all(a, b, c), sum_of_nine(a[i], b[i], c[i]), HALVES, HALVES) \
    TEST(variable, h1, uint16_t, h1, uint16_t, last(3, a, (h1)1, b), b[i], HALVES, HALVES) \
    TEST(constant, h1, uint16_t, h1, uint16_t, constants[3] * a, product_of(a[i], 0xC100), HALVES, HALVES) \
    TEST(place, h1, uint16_t, h8, uint16_t, a[((US8)b)[0] & 7], a[b[0] & 7], HALVES, HALVES) \
    TEST(shuffle, h8, uint16_t, h8, uint16_t, __builtin_shufflevector(a, b, 0, 9, 2, 11, 7, 6, 13, 12), (i < 4 ? i % 2 ? b[i] : a[i] : i < 6 ? a[11 - i] : b[11 - i]), HALVES, HALVES) \
    TEST(wide_shuffle, h32, uint16_t, h32, uint16_t, __builtin_shufflevector(a, b, 0, 32, 1, 33, 2, 34, 3, 35, 4, 36, 5, 37, 6, 38, 7, 39, 8, 40, 9, 41, 10, 42, 11, 43, 12, 44, 13, 45, 14, 46, 15, 47), i % 2 ? b[i / 2] : a[i / 2], HALVES, HALVES) \
    TEST(splat, h8, uint16_t, h1, uint16_t, (h8){} + a, sum_of(0, a[0]), HALVES, HALVES) \
    TEST(as_integer, uint64_t, uint64_t, h4, uint64_t, (uint64_t)a, a[0], HALVES, EXACT) \
    TEST(total, h1, uint16_t, h8, uint16_t, __builtin_reduce_in_order(a, b[0]), sum_of_each(a, 8, b[0]), HALVES, HALVES) \
    TEST(most, h1, uint16_t, h32, uint16_t, __builtin_reduce_max(a), greatest_of(a, 32), BELOW_15, HALVES) \
    TEST(four, struct four, uint16_t, struct four, uint16_t, turned(a, b.x), (i == 0 ? a[3] : i == 1 ? product_of(a[0], b[0]) : i == 2 ? a[1] : a[2] ^ 0x8000), HALVES, HALVES) \
    TEST(mixed, h1, uint16_t, struct four, uint16_t, exchanged((struct mixed){ a.x, 5, a.y }).x, a[1], HALVES, HALVES) \
    TEST(many, struct many, uint16_t, struct many, uint16_t, shifted(a, 5), a[(i + 5) % 24], HALVES, HALVES)

// (added in the order of the elements)
#define __builtin_reduce_in_order(vector, start) ({ h1 sum_ = start; for (int k_ = 0; k_ < 8; k_++) sum_ += vector[k_]; sum_; })

#define TEST(name, result, R, one, A, call, expected, operands, kind) FUNCTIONS(name, result, R, one, A, call, expected)
TESTS
#undef TEST
#define TEST(name, result, R, one, A, call, expected, operands, kind) ENTRY(name, result, R, one, A, operands, kind)

static const struct test tests[] = { TESTS };

static void fill(char *to, int size, int kind)
{
    for (int at = 0; at < size; at += 8)
    {
        uint64_t any = next() << 8 ^ next(), value = 0;
        for (int i = 0; i < 4; i++)
        {
            uint16_t bits = half_bits(), most = kind == BELOW_7 ? 0x5700 : kind == BELOW_15 ? 0x77FF : kind == POSITIVE_BELOW_8 ? 0x5BFF : 0x7BFF;
            if (kind != HALVES && (bits & 0x7FFF) > most) bits = (bits & 0x8000) | (bits & 0x3FFF);
            if (kind == POSITIVE_BELOW_8 || kind == POSITIVE_BELOW_16) bits &= 0x7FFF;
            value |= (uint64_t)bits << (16 * i);
        }

        if (kind == BYTES)
        {
            value = any % 3 ? any >> (any % 64) : any;
        }
        else if (kind == SINGLES || kind == DOUBLES)
        {
            // Two floats or a double: a half, or the middle of two, with a digit less or more far behind; or any
            int digits = kind == SINGLES ? 23 : 52, count = kind == SINGLES ? 2 : 1, all = 64 / count;
            uint64_t made = 0;
            for (int i = 0; i < count; i++)
            {
                uint16_t bits = value >> (16 * i);
                uint64_t one = extended(bits, digits, kind == SINGLES ? 127 : 1023, all);
                if (!is_none(bits) && any >> (4 * i) & 1) one += ((uint64_t)1 << (digits - 11)) * ((bits & 0x7C00) != 0) + (any >> (4 * i + 1) & 3) - 1;
                if (any >> 20 & 1) one = any >> (32 * i) & (~(uint64_t)0 >> (64 - all));
                made |= one << (32 * i);
            }

            value = made;
        }

        memcpy(to + at, &value, 8);
    }
}

static int is_same(const struct test *test, const char *made, const char *right)
{
    if (test->result != HALVES) return !memcmp(made, right, test->size);
    for (int at = 0; at < test->size; at += 2)
    {
        // (one that is no number is as good as another)
        uint16_t x, y;
        memcpy(&x, made + at, 2), memcpy(&y, right + at, 2);
        if (x != y && !(is_none(x) && is_none(y))) return 0;
    }
    return 1;
}

/// Writes the names of what was computed wrong, and says how many tests there are.
int failures(char *names, int room)
{
    int count = sizeof tests / sizeof *tests;
    state = 88172645463325252u, *names = 0;
    for (const struct test *test = tests; test < tests + count; test++)
    {
        for (int round = 0; round < 300; round++)
        {
            __attribute__((aligned(64))) char operands[3][256], made[320], right[320];
            for (int k = 0; k < 3; k++) fill(operands[k], sizeof operands[k], test->operands);

            // (what is not written stays as it is)
            memset(made, 0x55, sizeof made), memset(right, 0x55, sizeof right);
            test->made(made, operands[0], operands[1], operands[2]);
            test->right(right, operands[0], operands[1], operands[2]);
            if (is_same(test, made, right) && !memcmp(made + test->size, right + test->size, sizeof made - test->size)) continue;
            for (const char *name = test->name; *name && room > 2; room--) *names++ = *name++;
            *names++ = ' ', room--, *names = 0;
            break;
        }
    }
    return count;
}

static char names[20000];

/// How many tests there are, once each was run.
int functions(void) { return failures(names, sizeof names); }

/// The names of those that computed something else than they should.
const char *wrong(void) { return names; }

#ifdef MAIN
int puts(const char *text);

int main(void)
{
    return functions() ? puts(names), !!*names : 2;
}
#else
// (volatile, so that they are not made calls of themselves)
void *memcpy(void *restrict to, const void *restrict from, __SIZE_TYPE__ size)
{
    for (__SIZE_TYPE__ i = 0; i < size; i++) ((volatile char *)to)[i] = ((const char *)from)[i];
    return to;
}

void *memset(void *to, int value, __SIZE_TYPE__ size)
{
    for (__SIZE_TYPE__ i = 0; i < size; i++) ((volatile char *)to)[i] = value;
    return to;
}

int memcmp(const void *a, const void *b, __SIZE_TYPE__ size)
{
    for (__SIZE_TYPE__ i = 0; i < size; i++) if (((volatile char *)a)[i] != ((volatile char *)b)[i]) return 1;
    return 0;
}
#endif
