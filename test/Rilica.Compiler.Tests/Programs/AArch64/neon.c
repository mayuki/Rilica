// The functions of <arm_neon.h> that clang makes intrinsics of AArch64 of (llvm.aarch64.neon.*), each against what Arm's
// manual says it computes, written for one element with integers of 128 bits. `failures` tells the names of those that
// computed something else. On an AArch64 machine it finds none either, which is how the right-hand sides were checked:
//
//   clang --target=aarch64-linux-gnu -march=armv8.1-a+fp16+dotprod+i8mm -O2 -ffreestanding -nostdlib -static -DMAIN neon.c -fuse-ld=lld && qemu-aarch64 a.out
#include <arm_neon.h>
#include <arm_fp16.h>

typedef __int128 wide;

void *memcpy(void *restrict to, const void *restrict from, __SIZE_TYPE__ size);
void *memset(void *to, int value, __SIZE_TYPE__ size);
int memcmp(const void *a, const void *b, __SIZE_TYPE__ size);

// ---- What the functions are given ----

static uint64_t state;

static uint64_t next(void)
{
    state = state * 6364136223846793005u + 1442695040888963407u;
    return state ^ state >> 29;
}

/// Bytes in which elements of every size are at the ends of their range, next to them, small, or any.
static void fill(void *to, int size)
{
    static const uint64_t ends[] = {
        0, ~0ull, 0x8080808080808080, 0x7F7F7F7F7F7F7F7F, 0x8000800080008000, 0x7FFF7FFF7FFF7FFF, 0x8000000080000000, 0x7FFFFFFF7FFFFFFF,
        0x8000000000000000, 0x7FFFFFFFFFFFFFFF, 0x0101010101010101, 0x0001000100010001, 0x0000000100000001, 1, 0xFEFEFEFEFEFEFEFE, 0x80FF7F0001807FFF,
    };
    for (int i = 0; i < size; i += 8)
    {
        uint64_t kind = next() >> 32, value = next();
        value = kind % 8 < 3 ? ends[value >> 40 & 15] : kind % 8 == 3 ? value & 0x0F0F0F0F0F0F0F0F : kind % 8 == 4 ? value & 0x001F001F001F001F : value;
        memcpy((char *)to + i, &value, size - i < 8 ? size - i : 8);
    }
}

/// Numbers for the functions of floating point: of either sign, zeros, infinities and what is no number (a quiet one).
static float single_of(uint32_t bits)
{
    static const float some[] = { 0.0f, -0.0f, 1.0f, -1.5f, 3.25e30f, -7e-30f, __builtin_inff(), -__builtin_inff(), __builtin_nanf(""), 1e-45f,
        0.5f, 2.5f, -3.5f, 2147483648.0f, -2147483904.0f, 4294967296.0f };
    return bits % 3 ? some[bits / 3 % 16] : (int32_t)bits * 0.37f;
}

static float16_t half_of(uint32_t bits)
{
    static const float some[] = { 0.0f, -0.0f, 1.0f, -1.5f, 65504.0f, -7e-5f, __builtin_inff(), -__builtin_inff(), __builtin_nanf(""), 6e-8f,
        0.5f, 2.5f, -3.5f, 32768.0f, -32784.0f, 1e-3f };
    return (float16_t)(bits % 3 ? some[bits / 3 % 16] : (int32_t)bits * 3e-7f * (bits % 7 ? 1 : 100));
}

// ---- What Arm says ----

#define BITS(type) ((int)sizeof(type) * 8)
#define IS_SIGNED(type) ((type)-1 < (type)1)
#define MOST(type) (IS_SIGNED(type) ? ((wide)1 << (BITS(type) - 1)) - 1 : ((wide)1 << BITS(type)) - 1)
#define LEAST(type) (IS_SIGNED(type) ? -((wide)1 << (BITS(type) - 1)) : 0)

/// The nearest number that a type has.
#define SATURATED(type, value) ({ wide v_ = (value); (type)(v_ > MOST(type) ? MOST(type) : v_ < LEAST(type) ? LEAST(type) : v_); })

/// A number shifted to the left, or to the right by a negative count, where a half is rounded up or everything down.
static wide shifted(wide value, int by, int rounds)
{
    if (by >= 64) return value == 0 ? 0 : value < 0 ? -((wide)1 << 126) : (wide)1 << 126;
    if (by >= 0) return value * ((wide)1 << by);
    by = by < -65 ? 65 : -by;
    return (value + (rounds ? (wide)1 << (by - 1) : 0)) >> by;
}

static wide absolute(wide value) { return value < 0 ? -value : value; }
static wide greater(wide a, wide b) { return a > b ? a : b; }
static wide less(wide a, wide b) { return a < b ? a : b; }

static float greater_f(float a, float b) { return a != a ? a : b != b ? b : a == b ? (__builtin_signbit(a) ? b : a) : a > b ? a : b; }
static float less_f(float a, float b) { return a != a ? a : b != b ? b : a == b ? (__builtin_signbit(a) ? a : b) : a < b ? a : b; }
static float greater_number(float a, float b) { return a != a ? b : b != b ? a : greater_f(a, b); }
static float less_number(float a, float b) { return a != a ? b : b != b ? a : less_f(a, b); }

/// The integer next to a number: towards zero (z), the least (m) or the greatest (p), or the nearest one, of two the even
/// one (n) or the one away from zero (a).
static double whole(double value, char way)
{
    if (!(value < 4503599627370496.0 && value > -4503599627370496.0)) return value;
    int64_t integer = (int64_t)value;
    double rest = value - (double)integer, size = rest < 0 ? -rest : rest;
    int away = way == 'm' ? rest < 0 : way == 'p' ? rest > 0 : way == 'a' ? size >= 0.5 : way == 'n' ? size > 0.5 || (size == 0.5 && integer & 1) : 0;
    return (double)(integer + (away ? rest < 0 ? -1 : 1 : 0));
}

/// The nearest number that a type of integers has, and zero for what is no number.
#define CONVERTED(type, value) ({ \
    double n_ = (value); \
    n_ != n_ ? 0 : n_ <= (double)LEAST(type) ? (type)LEAST(type) : n_ >= (double)MOST(type) ? (type)MOST(type) : (type)n_; })

/// The estimates of 1/x and of 1/sqrt(x), of which 8 bits are right, for numbers that are given by their bits: `fraction`
/// of them after the point, and `all` of them. (FPRecipEstimate and FPRSqrtEstimate of Arm's pseudocode.)
static unsigned estimate_of_inverse(unsigned scaled) { return ((1 << 19) / (scaled * 2 + 1) + 1) / 2; }
static unsigned estimate_of_root(unsigned scaled)
{
    uint64_t a = scaled < 256 ? scaled * 2 + 1 : (scaled / 2 * 2 + 1) * 2, b = 512;
    while (a * (b + 1) * (b + 1) < 1 << 28) b++;
    return (b + 1) / 2;
}
static uint64_t estimate(uint64_t bits, int digits, int all, int root)
{
    uint64_t negative = bits >> (all - 1), sign = negative << (all - 1), most = ((uint64_t)1 << (all - 1 - digits)) - 1;
    uint64_t infinite = most << digits, none = infinite | (uint64_t)1 << (digits - 1);
    uint64_t fraction = (bits & (((uint64_t)1 << digits) - 1)) << (52 - digits);
    int exponent = bits >> digits & most, bias = most / 2;
    if (exponent == (int)most) return fraction || (root && negative) ? none : root ? 0 : sign;
    if (!exponent && !fraction) return sign | infinite;
    if (root && negative) return none;
    if (!root && !exponent && fraction < (uint64_t)1 << 50) return sign | infinite;
    if (!exponent) for (exponent = 1; !(fraction >> 52); exponent--) fraction <<= 1;
    unsigned scaled = 256 | (fraction >> 44 & 255);
    unsigned found = root ? estimate_of_root(exponent & 1 ? scaled >> 1 : scaled) : estimate_of_inverse(scaled);
    int to = root ? (3 * bias - 1 - exponent) >> 1 : 2 * bias - 1 - exponent;
    fraction = (uint64_t)(found & 255) << 44;
    if (to <= 0) fraction = (fraction | (uint64_t)1 << 52) >> (1 - to), to = 0;
    return sign | (uint64_t)to << digits | fraction >> (52 - digits);
}

/// A function of the bits of a number.
#define OF_BITS(type, integer, value, made) ({ \
    type x_ = (value); integer bits; memcpy(&bits, &x_, sizeof bits); bits = (made); memcpy(&x_, &bits, sizeof bits); x_; })
#define ESTIMATE(A, root) \
    (sizeof(A) == 2 ? (A)OF_BITS(float16_t, uint16_t, a[i], estimate(bits, 10, 16, root)) : \
     sizeof(A) == 4 ? (A)OF_BITS(float, uint32_t, a[i], estimate(bits, 23, 32, root)) : (A)OF_BITS(double, uint64_t, a[i], estimate(bits, 52, 64, root)))
#define EXPONENT(A) \
    (sizeof(A) == 2 ? (A)OF_BITS(float16_t, uint16_t, a[i], exponent_of(bits, 10, 16)) : \
     sizeof(A) == 4 ? (A)OF_BITS(float, uint32_t, a[i], exponent_of(bits, 23, 32)) : (A)OF_BITS(double, uint64_t, a[i], exponent_of(bits, 52, 64)))

/// The power of two that a number is brought near to 1 by (FPRecpX).
static uint64_t exponent_of(uint64_t bits, int digits, int all)
{
    uint64_t sign = bits >> (all - 1) << (all - 1), mask = (((uint64_t)1 << (all - 1 - digits)) - 1) << digits, exponent = bits & mask;
    if (exponent == mask && bits << (64 - digits)) return bits;
    return sign | (exponent ? ~bits & mask : mask - ((uint64_t)1 << digits));
}

/// Whether a product is of zero and an infinite number, which these instructions have a result for.
#define IS_NONE(x, y) (((x) == 0 && __builtin_isinf(y)) || (__builtin_isinf(x) && (y) == 0))
#define IS_SINGLE(A) (sizeof(A) == 4)
#define FMA(A, x, y, z) (IS_SINGLE(A) ? (A)__builtin_fmaf(x, y, z) : (A)__builtin_fma(x, y, z))
/// (The half of the first is exact but for the smallest, and the product does not become infinite before the sum is halved.)
#define ROOT_STEP(A, x, y) (sizeof(A) == 2 ? (A)((3 - (double)(x) * (y)) / 2) : __builtin_fabs(x) > 1 ? FMA(A, -(x) / 2, y, 1.5) : FMA(A, -(x), y, 3) / 2)

/// A number of half the bits, whose last bit says whether any were lost.
static float rounded_to_odd(double value)
{
    float near = (float)value;
    if (value != value || near == value) return near;
    int is_beyond = __builtin_fabs(near) > __builtin_fabs(value);
    return OF_BITS(float, uint32_t, near, (is_beyond ? bits - 1 : bits) | 1);
}

/// 2 to a power.
static double power(int of) { return OF_BITS(double, uint64_t, 0, (uint64_t)(1023 + of) << 52); }

/// A product of polynomials whose coefficients are bits.
static unsigned product_of_bits(unsigned a, unsigned b)
{
    unsigned product = 0;
    for (int i = 0; i < 8; i++) product ^= b >> i & 1 ? a << i : 0;
    return product;
}

static int leading_signs(int64_t value, int bits)
{
    int count = 0;
    while (count < bits - 1 && (value >> (bits - 2 - count) & 1) == (value >> (bits - 1) & 1)) count++;
    return count;
}

/// The elements of two vectors one after the other, for the functions of pairs.
#define PAIR(type, n, op) ({ type *x_ = i < (n) / 2 ? a : b; int k_ = 2 * (i % ((n) / 2)); (type)op(x_[k_], x_[k_ + 1]); })
#define SUM(x, y) ((x) + (y))

/// An operation on all elements.
#define ALL_OF(type, count, op) ({ type all_ = a[0]; for (int k_ = 1; k_ < (count); k_++) all_ = op(all_, a[k_]); all_; })

/// The sum of floating point as the instruction has it: of pairs, and of those.
#define SUM_OF_PAIRS(count) ((count) == 2 ? a[0] + a[1] : (a[0] + a[1]) + (a[2] + a[3]))

// ---- A test ----

/// A function, and the same computed one element after the other: both write what they make of up to three operands.
struct test
{
    const char *name;
    void (*made)(void *result, void *a, void *b, void *c);
    void (*right)(void *result, void *a, void *b, void *c);
    /// The bytes of each operand and of the result; the kind of the operands' and of the result's elements.
    int sizes[3], size;
    char operands, result;
};

/// Elements that are integers (of which bytes of any value are some), floating point, numbers of places in a table, and
/// floating point of which some are made of any bytes.
enum { INTEGERS, SINGLES, DOUBLES_, HALVES_, PLACES, ANY_SINGLES, ANY_DOUBLES, ANY_HALVES };

#define ENTRY(name, a, b, c, size, operands, result) { #name, made_##name, right_##name, { a, b, c }, size, operands, result },

/// A function that takes up to three vectors (or numbers) of elements of the types A, B and C and gives one of
/// elements of the type R, each of which is to be `expected`, in terms of the elements a, b, c and of the place i.
#define FUNCTIONS(name, result, R, one, A, two, B, three, C, call, expected) \
    static void made_##name(void *to, void *x, void *y, void *z) \
    { \
        one va; two vb; three vc; \
        memcpy(&va, x, sizeof va), memcpy(&vb, y, sizeof vb), memcpy(&vc, z, sizeof vc); \
        result made = call; \
        memcpy(to, &made, sizeof made); \
    } \
    static void right_##name(void *to, void *x, void *y, void *z) \
    { \
        A *a = x; B *b = y; C *c = z; R *r = to; \
        for (int i = 0; i < (int)(sizeof(result) / sizeof(R)); i++) r[i] = (R)(expected); \
    }
#define TEST(name, result, R, one, A, two, B, three, C, call, expected) FUNCTIONS(name, result, R, one, A, two, B, three, C, call, expected)

#define TEST1(name, result, R, one, A, expected) TEST(name, result, R, one, A, one, A, one, A, name(va), expected)
#define TEST2(name, result, R, one, A, two, B, expected) TEST(name, result, R, one, A, two, B, two, B, name(va, vb), expected)
#define TEST3(name, result, R, one, A, two, B, three, C, expected) TEST(name, result, R, one, A, two, B, three, C, name(va, vb, vc), expected)
#define TESTN(name, n, result, R, one, A, expected) TEST(name##_##n, result, R, one, A, one, A, one, A, name(va, n), expected)
#define TEST2N(name, n, result, R, one, A, two, B, expected) TEST(name##_##n, result, R, one, A, two, B, two, B, name(va, vb, n), expected)

/// The same for floating point.
#define TESTF(name, result, R, one, A, count, expected) \
    FUNCTIONS(name, result, R, one, A, one, A, one, A, expected##_CALL(name), expected(A, count))

/// The same where elements that are floating point are to be of any size, and may be no numbers.
#define TESTE(name, result, R, one, A, call, expected) FUNCTIONS(name, result, R, one, A, one, A, one, A, call, expected)

/// A conversion of floating point to integers.
#define TESTC(name, result, R, one, A, way) FUNCTIONS(name, result, R, one, A, one, A, one, A, name(va), CONVERTED(R, whole(a[i], way)))

// ---- The types: the ending of a function's name, an element, a vector of 64 bits and one of 128 ----

#define S8(X, ...) X(s8, int8_t, int8x8_t, int8x16_t, __VA_ARGS__)
#define S16(X, ...) X(s16, int16_t, int16x4_t, int16x8_t, __VA_ARGS__)
#define S32(X, ...) X(s32, int32_t, int32x2_t, int32x4_t, __VA_ARGS__)
#define S64(X, ...) X(s64, int64_t, int64x1_t, int64x2_t, __VA_ARGS__)
#define U8(X, ...) X(u8, uint8_t, uint8x8_t, uint8x16_t, __VA_ARGS__)
#define U16(X, ...) X(u16, uint16_t, uint16x4_t, uint16x8_t, __VA_ARGS__)
#define U32(X, ...) X(u32, uint32_t, uint32x2_t, uint32x4_t, __VA_ARGS__)
#define U64(X, ...) X(u64, uint64_t, uint64x1_t, uint64x2_t, __VA_ARGS__)
#define SIGNED(X, ...) S8(X, __VA_ARGS__) S16(X, __VA_ARGS__) S32(X, __VA_ARGS__) S64(X, __VA_ARGS__)
#define UNSIGNED(X, ...) U8(X, __VA_ARGS__) U16(X, __VA_ARGS__) U32(X, __VA_ARGS__) U64(X, __VA_ARGS__)
#define SHORT(X, ...) S8(X, __VA_ARGS__) S16(X, __VA_ARGS__) S32(X, __VA_ARGS__) U8(X, __VA_ARGS__) U16(X, __VA_ARGS__) U32(X, __VA_ARGS__)

// A type and the one of half its bits: the ending, the elements, the vector of 128 bits and that of 64 of the halves
#define HALVES_S(X, ...) \
    X(s16, int16_t, int8_t, uint8_t, int16x8_t, int8x8_t, uint8x8_t, __VA_ARGS__) \
    X(s32, int32_t, int16_t, uint16_t, int32x4_t, int16x4_t, uint16x4_t, __VA_ARGS__) \
    X(s64, int64_t, int32_t, uint32_t, int64x2_t, int32x2_t, uint32x2_t, __VA_ARGS__)
#define HALVES_U(X, ...) \
    X(u16, uint16_t, uint8_t, uint8_t, uint16x8_t, uint8x8_t, uint8x8_t, __VA_ARGS__) \
    X(u32, uint32_t, uint16_t, uint16_t, uint32x4_t, uint16x4_t, uint16x4_t, __VA_ARGS__) \
    X(u64, uint64_t, uint32_t, uint32_t, uint64x2_t, uint32x2_t, uint32x2_t, __VA_ARGS__)
#define HALVES(X, ...) HALVES_S(X, __VA_ARGS__) HALVES_U(X, __VA_ARGS__)

// A type and the one of twice its bits: the ending, the elements, the vectors of 64 bits and of 128 of the elements
#define DOUBLES(X, ...) \
    X(s8, int8_t, int16_t, int8x8_t, int16x4_t, int8x16_t, int16x8_t, __VA_ARGS__) \
    X(s16, int16_t, int32_t, int16x4_t, int32x2_t, int16x8_t, int32x4_t, __VA_ARGS__) \
    X(s32, int32_t, int64_t, int32x2_t, int64x1_t, int32x4_t, int64x2_t, __VA_ARGS__) \
    X(u8, uint8_t, uint16_t, uint8x8_t, uint16x4_t, uint8x16_t, uint16x8_t, __VA_ARGS__) \
    X(u16, uint16_t, uint32_t, uint16x4_t, uint32x2_t, uint16x8_t, uint32x4_t, __VA_ARGS__) \
    X(u32, uint32_t, uint64_t, uint32x2_t, uint64x1_t, uint32x4_t, uint64x2_t, __VA_ARGS__)

// ---- What is tested ----

#define UNARY(s, e, d, q, f, expected) \
    TEST1(v##f##_##s, d, e, d, e, expected(e, a[i])) TEST1(v##f##q_##s, q, e, q, e, expected(e, a[i]))
#define BINARY(s, e, d, q, f, expected) \
    TEST2(v##f##_##s, d, e, d, e, d, e, expected(e, a[i], b[i])) TEST2(v##f##q_##s, q, e, q, e, q, e, expected(e, a[i], b[i]))
#define PAIRS(s, e, d, q, f, op) \
    TEST2(v##f##_##s, d, e, d, e, d, e, PAIR(e, sizeof(d) / sizeof(e), op)) TEST2(v##f##q_##s, q, e, q, e, q, e, PAIR(e, sizeof(q) / sizeof(e), op))
#define PAIRSQ(s, e, d, q, f, op) TEST2(v##f##q_##s, q, e, q, e, q, e, PAIR(e, sizeof(q) / sizeof(e), op))
#define ACROSS(s, e, d, q, f, op) \
    TEST1(v##f##_##s, e, e, d, e, ALL_OF(e, sizeof(d) / sizeof(e), op)) TEST1(v##f##q_##s, e, e, q, e, ALL_OF(e, sizeof(q) / sizeof(e), op))
#define ACROSSQ(s, e, d, q, f, op) TEST1(v##f##q_##s, e, e, q, e, ALL_OF(e, sizeof(q) / sizeof(e), op))
#define SCALAR1(f, e, expected) TEST1(f, e, e, e, e, expected(e, a[i]))
#define SCALAR2(f, e, expected) TEST2(f, e, e, e, e, e, e, expected(e, a[i], b[i]))

#define ABS(e, x) absolute(x)
#define QABS(e, x) SATURATED(e, absolute(x))
#define QNEG(e, x) SATURATED(e, -(wide)(x))
#define CLS(e, x) leading_signs(x, BITS(e))
#define MAX(e, x, y) greater(x, y)
#define MIN(e, x, y) less(x, y)
#define ABD(e, x, y) absolute((wide)(x) - (y))
#define QADD(e, x, y) SATURATED(e, (wide)(x) + (y))
#define QSUB(e, x, y) SATURATED(e, (wide)(x) - (y))
#define HADD(e, x, y) (((wide)(x) + (y)) >> 1)
#define RHADD(e, x, y) (((wide)(x) + (y) + 1) >> 1)
#define HSUB(e, x, y) (((wide)(x) - (y)) >> 1)
#define SHL(e, x, y) shifted(x, (int8_t)(y), 0)
#define RSHL(e, x, y) shifted(x, (int8_t)(y), 1)
#define QSHL(e, x, y) SATURATED(e, SHL(e, x, y))
#define QRSHL(e, x, y) SATURATED(e, RSHL(e, x, y))

// Of a signed and an unsigned one
#define MIXED(s, e, d, q, f, other, oe, od, oq) \
    TEST2(v##f##_##s, d, e, d, e, od, oe, QADD(e, a[i], b[i])) TEST2(v##f##q_##s, q, e, q, e, oq, oe, QADD(e, a[i], b[i]))

// By a count that each element has, or the first for all
#define SHIFT(s, e, d, q, f, expected, c, cd, cq) \
    TEST2(v##f##_##s, d, e, d, e, cd, c, expected(e, a[i], b[i])) TEST2(v##f##q_##s, q, e, q, e, cq, c, expected(e, a[i], b[i]))
#define COUNT_8 int8_t, int8x8_t, int8x16_t
#define COUNT_16 int16_t, int16x4_t, int16x8_t
#define COUNT_32 int32_t, int32x2_t, int32x4_t
#define COUNT_64 int64_t, int64x1_t, int64x2_t
#define SHIFTS(f, expected) \
    S8(SHIFT, f, expected, COUNT_8) S16(SHIFT, f, expected, COUNT_16) S32(SHIFT, f, expected, COUNT_32) S64(SHIFT, f, expected, COUNT_64) \
    U8(SHIFT, f, expected, COUNT_8) U16(SHIFT, f, expected, COUNT_16) U32(SHIFT, f, expected, COUNT_32) U64(SHIFT, f, expected, COUNT_64)
#define ALIKE(s, e, d, q, f, expected, dup, c) \
    TEST(v##f##q_##s##_alike, q, e, q, e, c, c, c, c, v##f##q_##s(va, dup(vb)), expected(e, a[i], b[0])) \
    TEST(v##f##q_##s##_near, q, e, q, e, c, c, c, c, v##f##q_##s(va, dup(vb % 20)), expected(e, a[i], b[0] % 20))
#define ALIKES(f, expected) \
    S8(ALIKE, f, expected, vdupq_n_s8, int8_t) S16(ALIKE, f, expected, vdupq_n_s16, int16_t) \
    S32(ALIKE, f, expected, vdupq_n_s32, int32_t) S64(ALIKE, f, expected, vdupq_n_s64, int64_t) \
    U8(ALIKE, f, expected, vdupq_n_s8, int8_t) U16(ALIKE, f, expected, vdupq_n_s16, int16_t) \
    U32(ALIKE, f, expected, vdupq_n_s32, int32_t) U64(ALIKE, f, expected, vdupq_n_s64, int64_t)

// By a constant
#define BY(s, e, d, q, f, expected, n) \
    TESTN(v##f##_n_##s, n, d, e, d, e, expected(e, a[i], n)) TESTN(v##f##q_n_##s, n, q, e, q, e, expected(e, a[i], n))
#define RSHR(e, x, n) shifted(x, -(n), 1)
#define QSHLU(e, x, n) SATURATED(__typeof__(r[0]), shifted(x, n, 0))
#define UNSIGNED_BY(s, e, d, q, f, expected, n, ue, ud, uq) \
    TESTN(v##f##_n_##s, n, ud, ue, d, e, expected(e, a[i], n)) TESTN(v##f##q_n_##s, n, uq, ue, q, e, expected(e, a[i], n))

// The elements of the second, and the bits of the first where the shift leaves none
#define SLI(e, x, y, n) ((y) << (n) | ((x) & (((wide)1 << (n)) - 1)))
#define SRI(e, x, y, n) ((wide)(y) >> (n) | ((x) & ~(((wide)1 << (BITS(e) - (n))) - 1)))
#define INSERT(s, e, d, q, f, expected, n) \
    TEST2N(v##f##_n_##s, n, d, e, d, e, d, e, expected(e, a[i], (wide)b[i], n)) TEST2N(v##f##q_n_##s, n, q, e, q, e, q, e, expected(e, a[i], (wide)b[i], n))

// To half the bits
#define NARROW(s, w, h, uh, q, d, ud, f) TEST1(v##f##_##s, d, h, q, w, SATURATED(h, a[i]))
#define NARROW_U(s, w, h, uh, q, d, ud, f) TEST1(v##f##_##s, ud, uh, q, w, SATURATED(uh, a[i]))
#define NARROW_BY(s, w, h, uh, q, d, ud, f, rounds, n) TESTN(v##f##_n_##s, n, d, h, q, w, SATURATED(h, shifted(a[i], -(n), rounds)))
#define NARROW_U_BY(s, w, h, uh, q, d, ud, f, rounds, n) TESTN(v##f##_n_##s, n, ud, uh, q, w, SATURATED(uh, shifted(a[i], -(n), rounds)))
#define LOW_BY(s, w, h, uh, q, d, ud, f, n) TESTN(v##f##_n_##s, n, d, h, q, w, shifted(a[i], -(n), 1))
#define HIGH_HALF(s, w, h, uh, q, d, ud, f, op, rounds) \
    TEST2(v##f##_##s, d, h, q, w, q, w, ((wide)a[i] op b[i] + (rounds ? (wide)1 << (BITS(h) - 1) : 0)) >> BITS(h))
#define NARROW_BYS(n) \
    HALVES(LOW_BY, rshrn, n) HALVES(NARROW_BY, qshrn, 0, n) HALVES(NARROW_BY, qrshrn, 1, n) HALVES_S(NARROW_U_BY, qshrun, 0, n) \
    HALVES_S(NARROW_U_BY, qrshrun, 1, n)

// To twice the bits
#define PAIRS_WIDE(s, e, w, d, wd, q, wq, f) \
    TEST1(v##f##_##s, wd, w, d, e, (w)a[2 * i] + a[2 * i + 1]) TEST1(v##f##q_##s, wq, w, q, e, (w)a[2 * i] + a[2 * i + 1])
#define PAIRS_ADDED(s, e, w, d, wd, q, wq, f) \
    TEST2(v##f##_##s, wd, w, wd, w, d, e, (uint64_t)a[i] + b[2 * i] + b[2 * i + 1]) \
    TEST2(v##f##q_##s, wq, w, wq, w, q, e, (uint64_t)a[i] + b[2 * i] + b[2 * i + 1])
#define SUM_WIDE(s, e, w, d, wd, q, wq, f) \
    TEST1(v##f##q_##s, w, w, q, e, ({ w all_ = 0; for (int k_ = 0; k_ < (int)(sizeof(q) / sizeof(e)); k_++) all_ += a[k_]; all_; }))
#define PRODUCT(s, e, w, d, wd, q, wq, f) \
    TEST2(v##f##_##s, wq, w, d, e, d, e, (wide)a[i] * b[i]) \
    TEST2(v##f##_high_##s, wq, w, q, e, q, e, (wide)a[i + sizeof(d) / sizeof(e)] * b[i + sizeof(d) / sizeof(e)])
#define DIFFERENCE(s, e, w, d, wd, q, wq, f) TEST2(v##f##_##s, wq, w, d, e, d, e, absolute((wide)a[i] - b[i]))
#define DOUBLED(e, x, y) ({ wide p_ = 2 * (wide)(x) * (y); SATURATED(e, p_); })

#define QDMULH(e, x, y) SATURATED(e, 2 * (wide)(x) * (y) >> BITS(e))
#define QRDMULH(e, x, y) SATURATED(e, (2 * (wide)(x) * (y) + ((wide)1 << (BITS(e) - 1))) >> BITS(e))
#define BY_LANE(s, e, d, q, f, expected) \
    TEST2N(v##f##_lane_##s, 1, d, e, d, e, d, e, expected(e, a[i], b[1])) \
    TEST2N(v##f##q_lane_##s, 1, q, e, q, e, d, e, expected(e, a[i], b[1])) \
    TEST2N(v##f##_laneq_##s, 3, d, e, d, e, q, e, expected(e, a[i], b[3])) \
    TEST2N(v##f##q_laneq_##s, 3, q, e, q, e, q, e, expected(e, a[i], b[3])) \
    TEST(v##f##q_n_##s, q, e, q, e, e, e, e, e, v##f##q_n_##s(va, vb), expected(e, a[i], b[0]))

// Tables: the bytes of up to four vectors that follow each other, by numbers of which some are of none
#define TABLE(name, tables, size, result, call, otherwise) \
    FUNCTIONS(name, result, uint8_t, tables, uint8_t, result, uint8_t, result, uint8_t, call, b[i] < size ? a[b[i]] : otherwise)
#define TABLES(n, type) \
    TABLE(vqtbl##n##_u8, type, 16 * n, uint8x8_t, vqtbl##n##_u8(va, vb), 0) \
    TABLE(vqtbl##n##q_u8, type, 16 * n, uint8x16_t, vqtbl##n##q_u8(va, vb), 0) \
    TABLE(vqtbx##n##_u8, type, 16 * n, uint8x8_t, vqtbx##n##_u8(vc, va, vb), c[i]) \
    TABLE(vqtbx##n##q_u8, type, 16 * n, uint8x16_t, vqtbx##n##q_u8(vc, va, vb), c[i])
#define SHORT_TABLES(n, type) \
    TABLE(vtbl##n##_u8, type, 8 * n, uint8x8_t, vtbl##n##_u8(va, vb), 0) \
    TABLE(vtbx##n##_u8, type, 8 * n, uint8x8_t, vtbx##n##_u8(vc, va, vb), c[i])

// Structures of n elements in memory: to n vectors and back, one of them, one for all places, and vectors as they follow
#define MEMORY(name, e, t, length, call, expected) \
    static void made_##name(void *to, void *x_, void *y_, void *z_) { e *m = x_, *x = y_, *r = to; call; } \
    static void right_##name(void *to, void *x_, void *y_, void *z_) \
    { \
        e *m = x_, *x = y_, *r = to; \
        for (int i = 0; i < length; i++) expected; \
    }
#define STRUCTURES(n, s, e, t, count, lane) \
    MEMORY(vld##n##_##s, e, t, n * count, t all = vld##n##_##s(m); memcpy(r, &all, sizeof all), r[i % n * count + i / n] = m[i]) \
    MEMORY(vst##n##_##s, e, t, n * count, t all; memcpy(&all, m, sizeof all); vst##n##_##s(r, all), r[i] = m[i % n * count + i / n]) \
    MEMORY(vld##n##_lane_##s, e, t, n * count, \
        t all; memcpy(&all, m, sizeof all); all = vld##n##_lane_##s(x, all, lane); memcpy(r, &all, sizeof all), \
        r[i] = *(i % count == lane ? &x[i / count] : &m[i])) \
    MEMORY(vst##n##_lane_##s, e, t, n, t all; memcpy(&all, m, sizeof all); vst##n##_lane_##s(r, all, lane), r[i] = m[i * count + lane]) \
    MEMORY(vld##n##_dup_##s, e, t, n * count, t all = vld##n##_dup_##s(m); memcpy(r, &all, sizeof all), r[i] = m[i / count]) \
    MEMORY(vld1_##s##_x##n, e, t, n * count, t all = vld1_##s##_x##n(m); memcpy(r, &all, sizeof all), r[i] = m[i]) \
    MEMORY(vst1_##s##_x##n, e, t, n * count, t all; memcpy(&all, m, sizeof all); vst1_##s##_x##n(r, all), r[i] = m[i])
#define STRUCTURESQ(n, s, e, t, count, lane) \
    MEMORY(vld##n##q_##s, e, t, n * count, t all = vld##n##q_##s(m); memcpy(r, &all, sizeof all), r[i % n * count + i / n] = m[i]) \
    MEMORY(vst##n##q_##s, e, t, n * count, t all; memcpy(&all, m, sizeof all); vst##n##q_##s(r, all), r[i] = m[i % n * count + i / n]) \
    MEMORY(vld##n##q_lane_##s, e, t, n * count, \
        t all; memcpy(&all, m, sizeof all); all = vld##n##q_lane_##s(x, all, lane); memcpy(r, &all, sizeof all), \
        r[i] = *(i % count == lane ? &x[i / count] : &m[i])) \
    MEMORY(vst##n##q_lane_##s, e, t, n, t all; memcpy(&all, m, sizeof all); vst##n##q_lane_##s(r, all, lane), r[i] = m[i * count + lane]) \
    MEMORY(vld##n##q_dup_##s, e, t, n * count, t all = vld##n##q_dup_##s(m); memcpy(r, &all, sizeof all), r[i] = m[i / count]) \
    MEMORY(vld1q_##s##_x##n, e, t, n * count, t all = vld1q_##s##_x##n(m); memcpy(r, &all, sizeof all), r[i] = m[i]) \
    MEMORY(vst1q_##s##_x##n, e, t, n * count, t all; memcpy(&all, m, sizeof all); vst1q_##s##_x##n(r, all), r[i] = m[i])
#define STRUCTURES_OF(n) \
    STRUCTURES(n, u8, uint8_t, uint8x8x##n##_t, 8, 5) STRUCTURESQ(n, u8, uint8_t, uint8x16x##n##_t, 16, 13) \
    STRUCTURES(n, s16, int16_t, int16x4x##n##_t, 4, 2) STRUCTURESQ(n, s16, int16_t, int16x8x##n##_t, 8, 7) \
    STRUCTURES(n, u32, uint32_t, uint32x2x##n##_t, 2, 1) STRUCTURESQ(n, f32, float, float32x4x##n##_t, 4, 3) \
    STRUCTURES(n, u64, uint64_t, uint64x1x##n##_t, 1, 0) STRUCTURESQ(n, s64, int64_t, int64x2x##n##_t, 2, 1) \
    STRUCTURES(n, f16, float16_t, float16x4x##n##_t, 4, 1) STRUCTURESQ(n, f16, float16_t, float16x8x##n##_t, 8, 6)

// Floating point
#define FMAX(A, count) greater_f(a[i], b[i])
#define FMIN(A, count) less_f(a[i], b[i])
#define FMAXNM(A, count) greater_number(a[i], b[i])
#define FMINNM(A, count) less_number(a[i], b[i])
#define FABD(A, count) __builtin_fabs((A)(a[i] - b[i]))
#define FPAIR(A, count, op) ({ A *x_ = i < (count) / 2 ? a : b; int k_ = 2 * (i % ((count) / 2)); op(x_[k_], x_[k_ + 1]); })
#define FADDP(A, count) FPAIR(A, count, SUM)
#define FMAXP(A, count) FPAIR(A, count, greater_f)
#define FMINP(A, count) FPAIR(A, count, less_f)
#define FMAXNMP(A, count) FPAIR(A, count, greater_number)
#define FMINNMP(A, count) FPAIR(A, count, less_number)
#define FADDV(A, count) SUM_OF_PAIRS(count)
#define FMAXV(A, count) ALL_OF(A, count, greater_f)
#define FMINV(A, count) ALL_OF(A, count, less_f)
#define FMAXNMV(A, count) ALL_OF(A, count, greater_number)
#define FMINNMV(A, count) ALL_OF(A, count, less_number)
#define FMAX_CALL(f) f(va, vb)
#define FMIN_CALL FMAX_CALL
#define FMAXNM_CALL FMAX_CALL
#define FMINNM_CALL FMAX_CALL
#define FABD_CALL FMAX_CALL
#define FADDP_CALL FMAX_CALL
#define FMAXP_CALL FMAX_CALL
#define FMINP_CALL FMAX_CALL
#define FMAXNMP_CALL FMAX_CALL
#define FMINNMP_CALL FMAX_CALL
#define FADDV_CALL(f) f(va)
#define FMAXV_CALL FADDV_CALL
#define FMINV_CALL FADDV_CALL
#define FMAXNMV_CALL FADDV_CALL
#define FMINNMV_CALL FADDV_CALL
#define FLOATS(f, expected) \
    TESTF(v##f##_f32, float32x2_t, float, float32x2_t, float, 2, expected) TESTF(v##f##q_f32, float32x4_t, float, float32x4_t, float, 4, expected) \
    TESTF(v##f##q_f64, float64x2_t, double, float64x2_t, double, 2, expected) \
    TESTF(v##f##_f16, float16x4_t, float16_t, float16x4_t, float16_t, 4, expected) \
    TESTF(v##f##q_f16, float16x8_t, float16_t, float16x8_t, float16_t, 8, expected)
#define FLOATS_ACROSS(f, expected) \
    TESTF(v##f##_f32, float, float, float32x2_t, float, 2, expected) TESTF(v##f##q_f32, float, float, float32x4_t, float, 4, expected) \
    TESTF(v##f##q_f64, double, double, float64x2_t, double, 2, expected)
#define HALVES_ACROSS(f, expected) \
    TESTF(v##f##_f16, float16_t, float16_t, float16x4_t, float16_t, 4, expected) TESTF(v##f##q_f16, float16_t, float16_t, float16x8_t, float16_t, 8, expected)

#define TESTS_OF_INTEGERS \
    SHORT(BINARY, max, MAX) SHORT(BINARY, min, MIN) SHORT(BINARY, abd, ABD) \
    SHORT(BINARY, hadd, HADD) SHORT(BINARY, rhadd, RHADD) SHORT(BINARY, hsub, HSUB) \
    SIGNED(BINARY, qadd, QADD) UNSIGNED(BINARY, qadd, QADD) SIGNED(BINARY, qsub, QSUB) UNSIGNED(BINARY, qsub, QSUB) \
    S8(MIXED, uqadd, u8, uint8_t, uint8x8_t, uint8x16_t) S16(MIXED, uqadd, u16, uint16_t, uint16x4_t, uint16x8_t) \
    S32(MIXED, uqadd, u32, uint32_t, uint32x2_t, uint32x4_t) S64(MIXED, uqadd, u64, uint64_t, uint64x1_t, uint64x2_t) \
    U8(MIXED, sqadd, s8, int8_t, int8x8_t, int8x16_t) U16(MIXED, sqadd, s16, int16_t, int16x4_t, int16x8_t) \
    U32(MIXED, sqadd, s32, int32_t, int32x2_t, int32x4_t) U64(MIXED, sqadd, s64, int64_t, int64x1_t, int64x2_t) \
    SIGNED(UNARY, abs, ABS) SIGNED(UNARY, qabs, QABS) SIGNED(UNARY, qneg, QNEG) \
    S8(UNARY, cls, CLS) S16(UNARY, cls, CLS) S32(UNARY, cls, CLS) \
    SCALAR1(vabsd_s64, int64_t, ABS) SCALAR1(vqabsb_s8, int8_t, QABS) SCALAR1(vqabss_s32, int32_t, QABS) SCALAR1(vqabsd_s64, int64_t, QABS) \
    SCALAR1(vqnegh_s16, int16_t, QNEG) SCALAR1(vqnegs_s32, int32_t, QNEG) SCALAR1(vqnegd_s64, int64_t, QNEG) \
    SCALAR2(vqaddb_s8, int8_t, QADD) SCALAR2(vqaddh_u16, uint16_t, QADD) SCALAR2(vqadds_s32, int32_t, QADD) SCALAR2(vqadds_u32, uint32_t, QADD) \
    SCALAR2(vqaddd_s64, int64_t, QADD) SCALAR2(vqaddd_u64, uint64_t, QADD) SCALAR2(vqsubb_u8, uint8_t, QSUB) SCALAR2(vqsubh_s16, int16_t, QSUB) \
    SCALAR2(vqsubs_s32, int32_t, QSUB) SCALAR2(vqsubs_u32, uint32_t, QSUB) SCALAR2(vqsubd_s64, int64_t, QSUB) SCALAR2(vqsubd_u64, uint64_t, QSUB)

#define TESTS_OF_PAIRS \
    SHORT(PAIRS, padd, SUM) S64(PAIRSQ, padd, SUM) U64(PAIRSQ, padd, SUM) SHORT(PAIRS, pmax, greater) SHORT(PAIRS, pmin, less) \
    SHORT(ACROSS, addv, SUM) S64(ACROSSQ, addv, SUM) U64(ACROSSQ, addv, SUM) SHORT(ACROSS, maxv, greater) SHORT(ACROSS, minv, less) \
    DOUBLES(PAIRS_WIDE, paddl) DOUBLES(PAIRS_ADDED, padal) DOUBLES(SUM_WIDE, addlv) \
    TEST1(vaddlv_u8, uint16_t, uint16_t, uint8x8_t, uint8_t, a[0] + a[1] + a[2] + a[3] + a[4] + a[5] + a[6] + a[7]) \
    TEST1(vaddlv_s16, int32_t, int32_t, int16x4_t, int16_t, a[0] + a[1] + a[2] + a[3])

#define TESTS_OF_SHIFTS \
    SHIFTS(shl, SHL) SHIFTS(rshl, RSHL) SHIFTS(qshl, QSHL) SHIFTS(qrshl, QRSHL) \
    ALIKES(shl, SHL) ALIKES(rshl, RSHL) ALIKES(qshl, QSHL) ALIKES(qrshl, QRSHL) \
    TEST2(vshld_s64, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, SHL(int64_t, a[i], b[i])) \
    TEST2(vshld_u64, uint64_t, uint64_t, uint64_t, uint64_t, int64_t, int64_t, SHL(uint64_t, a[i], b[i])) \
    TEST2(vrshld_s64, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, RSHL(int64_t, a[i], b[i])) \
    TEST2(vrshld_u64, uint64_t, uint64_t, uint64_t, uint64_t, int64_t, int64_t, RSHL(uint64_t, a[i], b[i])) \
    TEST2(vqshlb_s8, int8_t, int8_t, int8_t, int8_t, int8_t, int8_t, QSHL(int8_t, a[i], b[i])) \
    TEST2(vqshls_s32, int32_t, int32_t, int32_t, int32_t, int32_t, int32_t, QSHL(int32_t, a[i], b[i])) \
    TEST2(vqrshls_u32, uint32_t, uint32_t, uint32_t, uint32_t, int32_t, int32_t, QRSHL(uint32_t, a[i], b[i])) \
    TEST2(vqrshld_s64, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, QRSHL(int64_t, a[i], b[i])) \
    TEST2(vqshld_u64, uint64_t, uint64_t, uint64_t, uint64_t, int64_t, int64_t, QSHL(uint64_t, a[i], b[i])) \
    SHORT(BY, rshr, RSHR, 1) SHORT(BY, rshr, RSHR, 3) SHORT(BY, rshr, RSHR, 8) S64(BY, rshr, RSHR, 64) U64(BY, rshr, RSHR, 33) \
    S16(BY, rshr, RSHR, 16) U32(BY, rshr, RSHR, 32) \
    SHORT(BY, qshl, QSHL, 0) SHORT(BY, qshl, QSHL, 1) SHORT(BY, qshl, QSHL, 7) S64(BY, qshl, QSHL, 63) U64(BY, qshl, QSHL, 5) \
    S8(UNSIGNED_BY, qshlu, QSHLU, 3, uint8_t, uint8x8_t, uint8x16_t) S16(UNSIGNED_BY, qshlu, QSHLU, 0, uint16_t, uint16x4_t, uint16x8_t) \
    S16(UNSIGNED_BY, qshlu, QSHLU, 15, uint16_t, uint16x4_t, uint16x8_t) S32(UNSIGNED_BY, qshlu, QSHLU, 9, uint32_t, uint32x2_t, uint32x4_t) \
    S64(UNSIGNED_BY, qshlu, QSHLU, 1, uint64_t, uint64x1_t, uint64x2_t) \
    UNSIGNED(INSERT, sli, SLI, 0) UNSIGNED(INSERT, sli, SLI, 3) UNSIGNED(INSERT, sri, SRI, 1) UNSIGNED(INSERT, sri, SRI, 5) \
    U8(INSERT, sri, SRI, 8) U64(INSERT, sri, SRI, 64)

#define TESTS_OF_HALVES \
    HALVES(NARROW, qmovn) HALVES_S(NARROW_U, qmovun) NARROW_BYS(1) NARROW_BYS(4) NARROW_BYS(8) \
    S32(LOW_16, ) S64(LOW_32, ) \
    HALVES(HIGH_HALF, addhn, +, 0) HALVES(HIGH_HALF, raddhn, +, 1) HALVES(HIGH_HALF, subhn, -, 0) HALVES(HIGH_HALF, rsubhn, -, 1) \
    TEST1(vqmovnh_s16, int8_t, int8_t, int16_t, int16_t, SATURATED(int8_t, a[i])) TEST1(vqmovns_u32, uint16_t, uint16_t, uint32_t, uint32_t, SATURATED(uint16_t, a[i])) \
    TEST1(vqmovnd_s64, int32_t, int32_t, int64_t, int64_t, SATURATED(int32_t, a[i])) TEST1(vqmovnd_u64, uint32_t, uint32_t, uint64_t, uint64_t, SATURATED(uint32_t, a[i])) \
    TEST1(vqmovund_s64, uint32_t, uint32_t, int64_t, int64_t, SATURATED(uint32_t, a[i])) \
    TESTN(vqshrnd_n_s64, 32, int32_t, int32_t, int64_t, int64_t, SATURATED(int32_t, shifted(a[i], -32, 0))) \
    TESTN(vqrshrnd_n_u64, 7, uint32_t, uint32_t, uint64_t, uint64_t, SATURATED(uint32_t, shifted(a[i], -7, 1))) \
    TESTN(vqrshrund_n_s64, 9, uint32_t, uint32_t, int64_t, int64_t, SATURATED(uint32_t, shifted(a[i], -9, 1)))
#define LOW_16(s, e, d, q, x) \
    TESTN(vrshrn_n_s32, 16, int16x4_t, int16_t, int32x4_t, int32_t, shifted(a[i], -16, 1)) \
    TESTN(vqrshrn_n_s32, 16, int16x4_t, int16_t, int32x4_t, int32_t, SATURATED(int16_t, shifted(a[i], -16, 1)))
#define LOW_32(s, e, d, q, x) \
    TESTN(vrshrn_n_u64, 32, uint32x2_t, uint32_t, uint64x2_t, uint64_t, shifted(a[i], -32, 1)) \
    TESTN(vqshrun_n_s64, 32, uint32x2_t, uint32_t, int64x2_t, int64_t, SATURATED(uint32_t, shifted(a[i], -32, 0)))

#define TESTS_OF_PRODUCTS \
    DOUBLES(PRODUCT, mull) DOUBLES(DIFFERENCE, abdl) \
    S16(BINARY, qdmulh, QDMULH) S32(BINARY, qdmulh, QDMULH) S16(BINARY, qrdmulh, QRDMULH) S32(BINARY, qrdmulh, QRDMULH) \
    S16(BY_LANE, qdmulh, QDMULH) S16(BY_LANE, qrdmulh, QRDMULH) \
    S32(BY_LANE32, qdmulh, QDMULH) S32(BY_LANE32, qrdmulh, QRDMULH) \
    TEST2(vqdmull_s16, int32x4_t, int32_t, int16x4_t, int16_t, int16x4_t, int16_t, DOUBLED(int32_t, a[i], b[i])) \
    TEST2(vqdmull_s32, int64x2_t, int64_t, int32x2_t, int32_t, int32x2_t, int32_t, DOUBLED(int64_t, a[i], b[i])) \
    TEST3(vqdmlal_s16, int32x4_t, int32_t, int32x4_t, int32_t, int16x4_t, int16_t, int16x4_t, int16_t, SATURATED(int32_t, (wide)a[i] + DOUBLED(int32_t, b[i], c[i]))) \
    TEST3(vqdmlsl_s32, int64x2_t, int64_t, int64x2_t, int64_t, int32x2_t, int32_t, int32x2_t, int32_t, SATURATED(int64_t, (wide)a[i] - DOUBLED(int64_t, b[i], c[i]))) \
    SCALAR2(vqdmulhh_s16, int16_t, QDMULH) SCALAR2(vqdmulhs_s32, int32_t, QDMULH) SCALAR2(vqrdmulhs_s32, int32_t, QRDMULH) \
    TEST2(vqdmullh_s16, int32_t, int32_t, int16_t, int16_t, int16_t, int16_t, DOUBLED(int32_t, a[i], b[i])) \
    TEST2(vqdmulls_s32, int64_t, int64_t, int32_t, int32_t, int32_t, int32_t, DOUBLED(int64_t, a[i], b[i])) \
    TEST2(vmul_p8, poly8x8_t, uint8_t, poly8x8_t, uint8_t, poly8x8_t, uint8_t, product_of_bits(a[i], b[i])) \
    TEST2(vmulq_p8, poly8x16_t, uint8_t, poly8x16_t, uint8_t, poly8x16_t, uint8_t, product_of_bits(a[i], b[i])) \
    TEST2(vmull_p8, poly16x8_t, uint16_t, poly8x8_t, uint8_t, poly8x8_t, uint8_t, product_of_bits(a[i], b[i]))
#define BY_LANE32(s, e, d, q, f, expected) \
    TEST2N(v##f##_lane_##s, 1, d, e, d, e, d, e, expected(e, a[i], b[1])) \
    TEST2N(v##f##q_laneq_##s, 2, q, e, q, e, q, e, expected(e, a[i], b[2]))

// Sums of four products of bytes added to what an element has, and of eight: the rows of one matrix by the columns of another
#define DOT(x, y) ((wide)(x)[0] * (y)[0] + (x)[1] * (y)[1] + (x)[2] * (y)[2] + (x)[3] * (y)[3])
#define SUMS_OF_FOUR(f, s, r, x, y) \
    TEST3(v##f##_##s, r##32x2_t, r##32_t, r##32x2_t, r##32_t, x##8x8_t, x##8_t, y##8x8_t, y##8_t, a[i] + DOT(b + 4 * i, c + 4 * i)) \
    TEST3(v##f##q_##s, r##32x4_t, r##32_t, r##32x4_t, r##32_t, x##8x16_t, x##8_t, y##8x16_t, y##8_t, a[i] + DOT(b + 4 * i, c + 4 * i))
#define SUM_BY(name, n, r, count, x, bytes, y, all) \
    TEST(name##_##n, r##32x##count##_t, r##32_t, r##32x##count##_t, r##32_t, x##8x##bytes##_t, x##8_t, y##8x##all##_t, y##8_t, \
        name(va, vb, vc, n), a[i] + DOT(b + 4 * i, c + 4 * n))
#define SUMS_BY_FOUR(f, s, r, x, y) \
    SUM_BY(v##f##_lane_##s, 1, r, 2, x, 8, y, 8) SUM_BY(v##f##_laneq_##s, 3, r, 2, x, 8, y, 16) \
    SUM_BY(v##f##q_lane_##s, 0, r, 4, x, 16, y, 8) SUM_BY(v##f##q_laneq_##s, 2, r, 4, x, 16, y, 16)
#define MATRICES(name, r, x, y) \
    TEST3(name, r##32x4_t, r##32_t, r##32x4_t, r##32_t, x##8x16_t, x##8_t, y##8x16_t, y##8_t, \
        a[i] + DOT(b + i / 2 * 8, c + i % 2 * 8) + DOT(b + i / 2 * 8 + 4, c + i % 2 * 8 + 4))

// The higher half of twice a product, rounded once it is added to a number or taken from it
#define QRDMLAH(e, x, y, z) SATURATED(e, ((wide)(x) * ((wide)1 << BITS(e)) + 2 * (wide)(y) * (z) + ((wide)1 << (BITS(e) - 1))) >> BITS(e))
#define QRDMLSH(e, x, y, z) SATURATED(e, ((wide)(x) * ((wide)1 << BITS(e)) - 2 * (wide)(y) * (z) + ((wide)1 << (BITS(e) - 1))) >> BITS(e))
#define ADDED(s, e, d, q, f, expected) \
    TEST3(v##f##_##s, d, e, d, e, d, e, d, e, expected(e, a[i], b[i], c[i])) TEST3(v##f##q_##s, q, e, q, e, q, e, q, e, expected(e, a[i], b[i], c[i])) \
    TEST(v##f##_lane_##s##_1, d, e, d, e, d, e, d, e, v##f##_lane_##s(va, vb, vc, 1), expected(e, a[i], b[i], c[1])) \
    TEST(v##f##q_laneq_##s##_3, q, e, q, e, q, e, q, e, v##f##q_laneq_##s(va, vb, vc, 3), expected(e, a[i], b[i], c[3]))
#define SCALAR3(f, e, expected) TEST3(f, e, e, e, e, e, e, e, e, expected(e, a[i], b[i], c[i]))

#define TESTS_OF_SUMS_OF_PRODUCTS \
    SUMS_OF_FOUR(dot, s32, int, int, int) SUMS_OF_FOUR(dot, u32, uint, uint, uint) SUMS_OF_FOUR(usdot, s32, int, uint, int) \
    SUMS_BY_FOUR(dot, s32, int, int, int) SUMS_BY_FOUR(dot, u32, uint, uint, uint) \
    SUMS_BY_FOUR(usdot, s32, int, uint, int) SUMS_BY_FOUR(sudot, s32, int, int, uint) \
    MATRICES(vmmlaq_s32, int, int, int) MATRICES(vmmlaq_u32, uint, uint, uint) MATRICES(vusmmlaq_s32, int, uint, int) \
    S16(ADDED, qrdmlah, QRDMLAH) S32(ADDED, qrdmlah, QRDMLAH) S16(ADDED, qrdmlsh, QRDMLSH) S32(ADDED, qrdmlsh, QRDMLSH) \
    SCALAR3(vqrdmlahh_s16, int16_t, QRDMLAH) SCALAR3(vqrdmlahs_s32, int32_t, QRDMLAH) \
    SCALAR3(vqrdmlshh_s16, int16_t, QRDMLSH) SCALAR3(vqrdmlshs_s32, int32_t, QRDMLSH)

#define TESTS_OF_TABLES \
    TABLES(1, uint8x16_t) TABLES(2, uint8x16x2_t) TABLES(3, uint8x16x3_t) TABLES(4, uint8x16x4_t) \
    SHORT_TABLES(1, uint8x8_t) SHORT_TABLES(2, uint8x8x2_t) SHORT_TABLES(3, uint8x8x3_t) SHORT_TABLES(4, uint8x8x4_t)

#define TESTS_OF_MEMORY STRUCTURES_OF(2) STRUCTURES_OF(3) STRUCTURES_OF(4)

#define TESTS_OF_FLOATS \
    FLOATS(max, FMAX) FLOATS(min, FMIN) FLOATS(maxnm, FMAXNM) FLOATS(minnm, FMINNM) FLOATS(abd, FABD) \
    FLOATS(padd, FADDP) FLOATS(pmax, FMAXP) FLOATS(pmin, FMINP) FLOATS(pmaxnm, FMAXNMP) FLOATS(pminnm, FMINNMP) \
    FLOATS_ACROSS(addv, FADDV) FLOATS_ACROSS(maxv, FMAXV) FLOATS_ACROSS(minv, FMINV) FLOATS_ACROSS(maxnmv, FMAXNMV) FLOATS_ACROSS(minnmv, FMINNMV) \
    HALVES_ACROSS(maxv, FMAXV) HALVES_ACROSS(minv, FMINV) HALVES_ACROSS(maxnmv, FMAXNMV) HALVES_ACROSS(minnmv, FMINNMV)

// (clang before 22 converts one half to 32 bits and drops the upper 16 of them, where the instruction gives the limit of 16)
#if __clang_major__ > 21
#define TESTC_OF_SHORT(name, way) TESTC(name, int16_t, int16_t, float16_t, float16_t, way)
#else
#define TESTC_OF_SHORT(name, way)
#endif
#define CONVERSIONS(f, way) \
    TESTC(v##f##_s32_f32, int32x2_t, int32_t, float32x2_t, float, way) TESTC(v##f##q_s32_f32, int32x4_t, int32_t, float32x4_t, float, way) \
    TESTC(v##f##_u32_f32, uint32x2_t, uint32_t, float32x2_t, float, way) TESTC(v##f##q_u32_f32, uint32x4_t, uint32_t, float32x4_t, float, way) \
    TESTC(v##f##_s64_f64, int64x1_t, int64_t, float64x1_t, double, way) TESTC(v##f##q_s64_f64, int64x2_t, int64_t, float64x2_t, double, way) \
    TESTC(v##f##_u64_f64, uint64x1_t, uint64_t, float64x1_t, double, way) TESTC(v##f##q_u64_f64, uint64x2_t, uint64_t, float64x2_t, double, way) \
    TESTC(v##f##s_s32_f32, int32_t, int32_t, float, float, way) TESTC(v##f##s_u32_f32, uint32_t, uint32_t, float, float, way) \
    TESTC(v##f##d_s64_f64, int64_t, int64_t, double, double, way) TESTC(v##f##d_u64_f64, uint64_t, uint64_t, double, double, way) \
    TESTC(v##f##_s16_f16, int16x4_t, int16_t, float16x4_t, float16_t, way) TESTC(v##f##q_s16_f16, int16x8_t, int16_t, float16x8_t, float16_t, way) \
    TESTC(v##f##_u16_f16, uint16x4_t, uint16_t, float16x4_t, float16_t, way) TESTC(v##f##q_u16_f16, uint16x8_t, uint16_t, float16x8_t, float16_t, way) \
    TESTC_OF_SHORT(v##f##h_s16_f16, way) TESTC(v##f##h_u16_f16, uint16_t, uint16_t, float16_t, float16_t, way) \
    TESTC(v##f##h_s32_f16, int32_t, int32_t, float16_t, float16_t, way) TESTC(v##f##h_u32_f16, uint32_t, uint32_t, float16_t, float16_t, way) \
    TESTC(v##f##h_s64_f16, int64_t, int64_t, float16_t, float16_t, way) TESTC(v##f##h_u64_f16, uint64_t, uint64_t, float16_t, float16_t, way)
#define TESTS_OF_CONVERSIONS CONVERSIONS(cvt, 'z') CONVERSIONS(cvtn, 'n') CONVERSIONS(cvta, 'a') CONVERSIONS(cvtm, 'm') CONVERSIONS(cvtp, 'p')

// With numbers of any size: what is made of one or of two numbers, as numbers and as truth values
#define ANY(f, call, expected) \
    TESTE(v##f##_f32, float32x2_t, float, float32x2_t, float, v##f##_f32 call, expected(float)) \
    TESTE(v##f##q_f32, float32x4_t, float, float32x4_t, float, v##f##q_f32 call, expected(float)) \
    TESTE(v##f##_f64, float64x1_t, double, float64x1_t, double, v##f##_f64 call, expected(double)) \
    TESTE(v##f##q_f64, float64x2_t, double, float64x2_t, double, v##f##q_f64 call, expected(double)) \
    TESTE(v##f##_f16, float16x4_t, float16_t, float16x4_t, float16_t, v##f##_f16 call, expected(float16_t)) \
    TESTE(v##f##q_f16, float16x8_t, float16_t, float16x8_t, float16_t, v##f##q_f16 call, expected(float16_t)) \
    ANY1(f, call, expected)
#define ANY1(f, call, expected) \
    TESTE(v##f##s_f32, float, float, float, float, v##f##s_f32 call, expected(float)) \
    TESTE(v##f##d_f64, double, double, double, double, v##f##d_f64 call, expected(double)) \
    TESTE(v##f##h_f16, float16_t, float16_t, float16_t, float16_t, v##f##h_f16 call, expected(float16_t))
#define TRUTHS(f, op) \
    TESTE(v##f##_f32, uint32x2_t, uint32_t, float32x2_t, float, v##f##_f32(va, vb), -(__builtin_fabsf(a[i]) op __builtin_fabsf(b[i]))) \
    TESTE(v##f##q_f32, uint32x4_t, uint32_t, float32x4_t, float, v##f##q_f32(va, vb), -(__builtin_fabsf(a[i]) op __builtin_fabsf(b[i]))) \
    TESTE(v##f##_f64, uint64x1_t, uint64_t, float64x1_t, double, v##f##_f64(va, vb), -(int64_t)(__builtin_fabs(a[i]) op __builtin_fabs(b[i]))) \
    TESTE(v##f##q_f64, uint64x2_t, uint64_t, float64x2_t, double, v##f##q_f64(va, vb), -(int64_t)(__builtin_fabs(a[i]) op __builtin_fabs(b[i]))) \
    TESTE(v##f##s_f32, uint32_t, uint32_t, float, float, v##f##s_f32(va, vb), -(__builtin_fabsf(a[i]) op __builtin_fabsf(b[i]))) \
    TESTE(v##f##d_f64, uint64_t, uint64_t, double, double, v##f##d_f64(va, vb), -(int64_t)(__builtin_fabs(a[i]) op __builtin_fabs(b[i]))) \
    TESTE(v##f##_f16, uint16x4_t, uint16_t, float16x4_t, float16_t, v##f##_f16(va, vb), -(__builtin_fabsf(a[i]) op __builtin_fabsf(b[i]))) \
    TESTE(v##f##q_f16, uint16x8_t, uint16_t, float16x8_t, float16_t, v##f##q_f16(va, vb), -(__builtin_fabsf(a[i]) op __builtin_fabsf(b[i]))) \
    TESTE(v##f##h_f16, uint16_t, uint16_t, float16_t, float16_t, v##f##h_f16(va, vb), -(__builtin_fabsf(a[i]) op __builtin_fabsf(b[i])))
#define FMULX(A) IS_NONE(a[i], b[i]) ? (__builtin_signbit(a[i]) != __builtin_signbit(b[i]) ? -2 : 2) : a[i] * b[i]
#define FRECPS(A) IS_NONE(a[i], b[i]) ? 2 : FMA(A, -a[i], b[i], 2)
#define FRSQRTS(A) IS_NONE(a[i], b[i]) ? 1.5 : ROOT_STEP(A, a[i], b[i])
#define FRECPE(A) ESTIMATE(A, 0)
#define FRSQRTE(A) ESTIMATE(A, 1)
#define ABD_F(A) __builtin_fabs((A)(a[i] - b[i]))

// Numbers with a fixed point, of `n` bits after it
#define FIXED(n, m) \
    TESTE(vcvt_n_f32_s32_##n, float32x2_t, float, int32x2_t, int32_t, vcvt_n_f32_s32(va, n), (float)a[i] * power(-n)) \
    TESTE(vcvtq_n_f32_u32_##n, float32x4_t, float, uint32x4_t, uint32_t, vcvtq_n_f32_u32(va, n), (float)a[i] * power(-n)) \
    TESTE(vcvtq_n_f64_s64_##m, float64x2_t, double, int64x2_t, int64_t, vcvtq_n_f64_s64(va, m), (double)a[i] * power(-m)) \
    TESTE(vcvt_n_f64_u64_##m, float64x1_t, double, uint64x1_t, uint64_t, vcvt_n_f64_u64(va, m), (double)a[i] * power(-m)) \
    TESTE(vcvts_n_f32_s32_##n, float, float, int32_t, int32_t, vcvts_n_f32_s32(va, n), (float)a[i] * power(-n)) \
    TESTE(vcvtd_n_f64_u64_##m, double, double, uint64_t, uint64_t, vcvtd_n_f64_u64(va, m), (double)a[i] * power(-m)) \
    TESTE(vcvtq_n_s32_f32_##n, int32x4_t, int32_t, float32x4_t, float, vcvtq_n_s32_f32(va, n), CONVERTED(int32_t, a[i] * power(n))) \
    TESTE(vcvt_n_u32_f32_##n, uint32x2_t, uint32_t, float32x2_t, float, vcvt_n_u32_f32(va, n), CONVERTED(uint32_t, a[i] * power(n))) \
    TESTE(vcvtq_n_s64_f64_##m, int64x2_t, int64_t, float64x2_t, double, vcvtq_n_s64_f64(va, m), CONVERTED(int64_t, a[i] * power(m))) \
    TESTE(vcvt_n_u64_f64_##m, uint64x1_t, uint64_t, float64x1_t, double, vcvt_n_u64_f64(va, m), CONVERTED(uint64_t, a[i] * power(m))) \
    TESTE(vcvts_n_u32_f32_##n, uint32_t, uint32_t, float, float, vcvts_n_u32_f32(va, n), CONVERTED(uint32_t, a[i] * power(n))) \
    TESTE(vcvtd_n_s64_f64_##m, int64_t, int64_t, double, double, vcvtd_n_s64_f64(va, m), CONVERTED(int64_t, a[i] * power(m)))

// (Arm's description of vcvth_n_* names the instructions for an integer of 16 bits, also where the function has one of 32 or 64.
// They leave zeros above, so that a negative number is none in an int32_t. qemu 8.2 has the sign there, unlike a machine:
// under it vcvth_n_s32_f16 and vcvth_n_s64_f16 are told as wrong)
#define FIXED_HALVES(n) \
    TESTE(vcvt_n_f16_s16_##n, float16x4_t, float16_t, int16x4_t, int16_t, vcvt_n_f16_s16(va, n), a[i] * power(-n)) \
    TESTE(vcvtq_n_f16_u16_##n, float16x8_t, float16_t, uint16x8_t, uint16_t, vcvtq_n_f16_u16(va, n), a[i] * power(-n)) \
    TESTE(vcvth_n_f16_s16_##n, float16_t, float16_t, int16_t, int16_t, vcvth_n_f16_s16(va, n), a[i] * power(-n)) \
    TESTE(vcvtq_n_s16_f16_##n, int16x8_t, int16_t, float16x8_t, float16_t, vcvtq_n_s16_f16(va, n), CONVERTED(int16_t, a[i] * power(n))) \
    TESTE(vcvt_n_u16_f16_##n, uint16x4_t, uint16_t, float16x4_t, float16_t, vcvt_n_u16_f16(va, n), CONVERTED(uint16_t, a[i] * power(n))) \
    TESTE(vcvth_n_f16_s32_##n, float16_t, float16_t, int32_t, int32_t, vcvth_n_f16_s32(va, n), (int16_t)a[i] * power(-n)) \
    TESTE(vcvth_n_f16_u64_##n, float16_t, float16_t, uint64_t, uint64_t, vcvth_n_f16_u64(va, n), (uint16_t)a[i] * power(-n)) \
    TESTE(vcvth_n_s16_f16_##n, int16_t, int16_t, float16_t, float16_t, vcvth_n_s16_f16(va, n), CONVERTED(int16_t, a[i] * power(n))) \
    TESTE(vcvth_n_s32_f16_##n, int32_t, int32_t, float16_t, float16_t, vcvth_n_s32_f16(va, n), (uint16_t)CONVERTED(int16_t, a[i] * power(n))) \
    TESTE(vcvth_n_s64_f16_##n, int64_t, int64_t, float16_t, float16_t, vcvth_n_s64_f16(va, n), (uint16_t)CONVERTED(int16_t, a[i] * power(n))) \
    TESTE(vcvth_n_u64_f16_##n, uint64_t, uint64_t, float16_t, float16_t, vcvth_n_u64_f16(va, n), CONVERTED(uint16_t, a[i] * power(n)))

// Halves as floats and back, which every processor has, and a product and a sum of them rounded once
#define TESTS_OF_HALF_PRECISION \
    TEST1(vcvt_f32_f16, float32x4_t, float, float16x4_t, float16_t, a[i]) TEST1(vcvt_f16_f32, float16x4_t, float16_t, float32x4_t, float, a[i]) \
    TEST1(vcvt_high_f32_f16, float32x4_t, float, float16x8_t, float16_t, a[i + 4]) \
    TEST2(vcvt_high_f16_f32, float16x8_t, float16_t, float16x4_t, float16_t, float32x4_t, float, *(i < 4 ? &a[i] : (float16_t[]){ b[i - 4] })) \
    TESTE(vfma_f16, float16x4_t, float16_t, float16x4_t, float16_t, vfma_f16(va, vb, vc), FMA(float16_t, b[i], c[i], a[i])) \
    TESTE(vfmsq_f16, float16x8_t, float16_t, float16x8_t, float16_t, vfmsq_f16(va, vb, vc), FMA(float16_t, -b[i], c[i], a[i])) \
    TESTE(vfmah_f16, float16_t, float16_t, float16_t, float16_t, vfmah_f16(va, vb, vc), FMA(float16_t, b[i], c[i], a[i])) \
    FIXED_HALVES(1) FIXED_HALVES(9) FIXED_HALVES(16)

#define TESTS_OF_ANY_FLOATS \
    TRUTHS(cage, >=) TRUTHS(cagt, >) TRUTHS(cale, <=) TRUTHS(calt, <) \
    ANY(mulx, (va, vb), FMULX) ANY(recps, (va, vb), FRECPS) ANY(rsqrts, (va, vb), FRSQRTS) \
    ANY(recpe, (va), FRECPE) ANY(rsqrte, (va), FRSQRTE) ANY1(recpx, (va), EXPONENT) ANY1(abd, (va, vb), ABD_F) \
    TEST1(vrecpe_u32, uint32x2_t, uint32_t, uint32x2_t, uint32_t, a[i] >> 31 ? estimate_of_inverse(a[i] >> 23) << 23 : ~0u) \
    TEST1(vrecpeq_u32, uint32x4_t, uint32_t, uint32x4_t, uint32_t, a[i] >> 31 ? estimate_of_inverse(a[i] >> 23) << 23 : ~0u) \
    TEST1(vrsqrte_u32, uint32x2_t, uint32_t, uint32x2_t, uint32_t, a[i] >> 30 ? estimate_of_root(a[i] >> 23) << 23 : ~0u) \
    TEST1(vrsqrteq_u32, uint32x4_t, uint32_t, uint32x4_t, uint32_t, a[i] >> 30 ? estimate_of_root(a[i] >> 23) << 23 : ~0u) \
    TESTE(vcvtx_f32_f64, float32x2_t, float, float64x2_t, double, vcvtx_f32_f64(va), rounded_to_odd(a[i])) \
    TESTE(vcvtxd_f32_f64, float, float, double, double, vcvtxd_f32_f64(va), rounded_to_odd(a[i])) \
    FIXED(1, 1) FIXED(15, 30) FIXED(32, 64)

#define TESTS \
    TESTS_OF_INTEGERS TESTS_OF_PAIRS TESTS_OF_SHIFTS TESTS_OF_HALVES TESTS_OF_PRODUCTS TESTS_OF_SUMS_OF_PRODUCTS TESTS_OF_TABLES TESTS_OF_MEMORY TESTS_OF_FLOATS TESTS_OF_CONVERSIONS \
    TESTS_OF_ANY_FLOATS TESTS_OF_HALF_PRECISION

TESTS

// The same once more, as a table of what they made
#undef TEST
#undef TESTF
#undef TESTC
#undef TESTE
#undef TABLE
#undef MEMORY
#define TEST(name, result, R, one, A, two, B, three, C, call, expected) ENTRY(name, sizeof(one), sizeof(two), sizeof(three), sizeof(result), INTEGERS, INTEGERS)
#define KIND(A) (sizeof(A) == 2 ? HALVES_ : sizeof(A) == 4 ? SINGLES : DOUBLES_)
#define TESTF(name, result, R, one, A, count, expected) ENTRY(name, sizeof(one), sizeof(one), sizeof(one), sizeof(result), KIND(A), KIND(R))
#define TESTC(name, result, R, one, A, way) ENTRY(name, sizeof(one), sizeof(one), sizeof(one), sizeof(result), KIND(A), INTEGERS)
#define KIND_OF(A, halves, singles, doubles) _Generic((A){0}, float16_t: halves, float: singles, double: doubles, default: INTEGERS)
#define TESTE(name, result, R, one, A, call, expected) \
    ENTRY(name, sizeof(one), sizeof(one), sizeof(one), sizeof(result), KIND_OF(A, ANY_HALVES, ANY_SINGLES, ANY_DOUBLES), KIND_OF(R, HALVES_, SINGLES, DOUBLES_))
#define TABLE(name, tables, size, result, call, otherwise) ENTRY(name, sizeof(tables), sizeof(result), sizeof(result), sizeof(result), PLACES, INTEGERS)
#define MEMORY(name, e, t, length, call, expected) ENTRY(name, sizeof(t), sizeof(t), 0, length * sizeof(e), INTEGERS, INTEGERS)

static const struct test tests[] = { TESTS };

static int is_same(const struct test *test, const void *made, const void *right)
{
    if (test->result == INTEGERS) return !memcmp(made, right, test->size);
    for (int at = 0; at < test->size && test->result == HALVES_; at += 2)
    {
        float16_t f, g;
        memcpy(&f, (char *)made + at, 2), memcpy(&g, (char *)right + at, 2);
        if (memcmp(&f, &g, 2) && (f == f || g == g)) return 0;
    }
    if (test->result == HALVES_) return 1;
    for (int at = 0; at < test->size; at += test->result == SINGLES ? 4 : 8)
    {
        // (one that is no number is as good as another)
        float f, g; double d, h;
        memcpy(&f, (char *)made + at, 4), memcpy(&g, (char *)right + at, 4);
        memcpy(&d, (char *)made + at, 8), memcpy(&h, (char *)right + at, 8);
        if (test->result == SINGLES ? memcmp(&f, &g, 4) && (f == f || g == g) : memcmp(&d, &h, 8) && (d == d || h == h)) return 0;
    }
    return 1;
}

/// Writes the names of the functions that computed something wrong, and says how many functions there are.
int failures(char *names, int room)
{
    int count = sizeof tests / sizeof *tests;
    state = 88172645463325252u, *names = 0;
    for (const struct test *test = tests; test < tests + count; test++)
    {
        for (int round = 0; round < 200; round++)
        {
            __attribute__((aligned(16))) char operands[3][80], made[80], right[80];
            for (int k = 0; k < 3; k++)
            {
                fill(operands[k], sizeof operands[k]);
                for (int i = 0; i < 16 && test->operands == SINGLES; i++) ((float *)operands[k])[i] = single_of(next() >> 32);
                for (int i = 0; i < 8 && test->operands == DOUBLES_; i++) ((double *)operands[k])[i] = single_of(next() >> 32);
                for (int i = 0; i < 40 && test->operands == HALVES_; i++) ((float16_t *)operands[k])[i] = half_of(next() >> 32);
                for (int i = 0; i < 40 && test->operands == ANY_HALVES; i++) if (next() >> 63) ((float16_t *)operands[k])[i] = half_of(next() >> 32);
                for (int i = 0; i < 16 && test->operands == ANY_SINGLES; i++) if (next() >> 62) ((float *)operands[k])[i] = single_of(next() >> 32);
                for (int i = 0; i < 8 && test->operands == ANY_DOUBLES; i++) if (next() >> 63) ((double *)operands[k])[i] = single_of(next() >> 32);
                for (int i = 0; i < 16 && test->operands == PLACES && k == 1 && round % 3; i++) operands[k][i] &= 0x3F;
            }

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

static char names[100000];

/// How many functions there are, once each was called.
int functions(void) { return failures(names, sizeof names); }

/// The names of those that computed something else than they should.
const char *wrong(void) { return names; }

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

#ifdef MAIN
static long call(long number, long a, long b, long c)
{
    register long x8 __asm__("x8") = number, x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
    __asm__ volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2) : "memory");
    return x0;
}

void _start(void)
{
    int count = functions(), length = 0;
    while (names[length]) length++;
    call(64, 1, (long)names, length);
    call(94, length || !count, 0, 0);
}
#endif
