// Vectors: values of several elements that one operation computes all of. Written with the vector types of the
// compiler (128, 256 and 512 bits, and narrower than 128), and as loops that the compiler makes vectors of.
extern void emit(long long value);

typedef signed char i8x16 __attribute__((vector_size(16)));
typedef unsigned char u8x16 __attribute__((vector_size(16)));
typedef short i16x8 __attribute__((vector_size(16)));
typedef unsigned short u16x8 __attribute__((vector_size(16)));
typedef int i32x4 __attribute__((vector_size(16)));
typedef unsigned u32x4 __attribute__((vector_size(16)));
typedef long long i64x2 __attribute__((vector_size(16)));
typedef unsigned long long u64x2 __attribute__((vector_size(16)));
typedef float f32x4 __attribute__((vector_size(16)));
typedef double f64x2 __attribute__((vector_size(16)));

typedef int i32x8 __attribute__((vector_size(32)));
typedef unsigned char u8x32 __attribute__((vector_size(32)));
typedef long long i64x4 __attribute__((vector_size(32)));
typedef double f64x4 __attribute__((vector_size(32)));
typedef float f32x8 __attribute__((vector_size(32)));
typedef int i32x16 __attribute__((vector_size(64)));
typedef unsigned short u16x32 __attribute__((vector_size(64)));
typedef long long i64x8 __attribute__((vector_size(64)));

typedef unsigned char u8x4 __attribute__((vector_size(4)));
typedef unsigned char u8x8 __attribute__((vector_size(8)));
typedef short i16x4 __attribute__((vector_size(8)));
typedef int i32x2 __attribute__((vector_size(8)));
typedef float f32x2 __attribute__((vector_size(8)));
typedef unsigned short u16x2 __attribute__((vector_size(4)));

// A vector in memory where nothing says how it is aligned
typedef i32x4 i32x4_anywhere __attribute__((aligned(1)));
typedef u8x16 u8x16_anywhere __attribute__((aligned(1)));
typedef f64x4 f64x4_anywhere __attribute__((aligned(1)));
typedef i32x16 i32x16_anywhere __attribute__((aligned(1)));

#define NOINLINE __attribute__((noinline))
#define EMIT_ALL(v, n) do { for (int emit_i = 0; emit_i < (n); emit_i++) emit((long long)(v)[emit_i]); } while (0)
#define EMIT_REAL(v, n) do { for (int emit_i = 0; emit_i < (n); emit_i++) emit((long long)((v)[emit_i] * 4096.0)); } while (0)

static unsigned state = 12345;

static NOINLINE unsigned next(void)
{
    state = state * 1103515245u + 12345u;
    return state >> 8;
}

// ---- Arithmetic of every kind of element ----

static NOINLINE i8x16 bytes(i8x16 a, i8x16 b) { return (a + b) * (a - b) ^ (a & b) | (b >> 2); }
static NOINLINE u8x16 ubytes(u8x16 a, u8x16 b) { return (a + b) * (a - b) ^ (a | b) ^ (a >> 3) ^ (b << 1); }
static NOINLINE i16x8 shorts(i16x8 a, i16x8 b) { return (a * b) - (a >> 3) + (b << 2) + ~a; }
static NOINLINE u16x8 ushorts(u16x8 a, u16x8 b) { return (a * b) - (a >> 3) + (b << 2) + ~a; }
static NOINLINE i32x4 ints(i32x4 a, i32x4 b) { return (a * b) + (a >> 5) - (b << 3) ^ -a; }
static NOINLINE u32x4 uints(u32x4 a, u32x4 b) { return (a * b) + (a >> 5) - (b << 3) ^ -a; }
static NOINLINE i64x2 longs(i64x2 a, i64x2 b) { return (a * b) + (a >> 7) - (b << 9) ^ -a; }
static NOINLINE u64x2 ulongs(u64x2 a, u64x2 b) { return (a * b) + (a >> 7) - (b << 9) ^ -a; }
static NOINLINE f32x4 floats(f32x4 a, f32x4 b) { return (a + b) * (a - b) / (b + 3.5f) - -a; }
static NOINLINE f64x2 doubles(f64x2 a, f64x2 b) { return (a + b) * (a - b) / (b + 3.5) - -a; }

static NOINLINE i32x4 divide(i32x4 a, i32x4 b) { return a / b + a % b; }
static NOINLINE u32x4 udivide(u32x4 a, u32x4 b) { return a / b + a % b; }
static NOINLINE i16x8 divide_shorts(i16x8 a, i16x8 b) { return a / b - a % b; }
static NOINLINE u64x2 udivide_longs(u64x2 a, u64x2 b) { return a / b ^ a % b; }

// Each element by a count of its own, and all by one that is no constant
static NOINLINE i32x4 shift_each(i32x4 a, i32x4 by) { return (a << by) ^ (a >> by); }
static NOINLINE u16x8 shift_each_short(u16x8 a, u16x8 by) { return (a << by) + (a >> by); }
static NOINLINE u32x4 shift_all(u32x4 a, int by) { return (a << by) | (a >> (32 - by)); }
static NOINLINE i64x2 shift_all_long(i64x2 a, int by) { return (a >> by) - (a << by); }
static NOINLINE u8x16 shift_all_bytes(u8x16 a, int by) { return (a << by) ^ (a >> by); }

// The bits that are shifted out come in again at the other end
static NOINLINE u32x4 rotate_each(u32x4 a) { return (a << (u32x4){ 1, 7, 12, 18 }) | (a >> (u32x4){ 31, 25, 20, 14 }); }
static NOINLINE u32x4 rotate_by(u32x4 a, u32x4 by) { by &= 31; return (a << by) | (a >> ((32 - by) & 31)); }
static NOINLINE u64x2 rotate_longs(u64x2 a, u64x2 by) { by &= 63; return (a >> by) | (a << ((64 - by) & 63)); }
static NOINLINE u16x8 rotate_shorts(u16x8 a) { return (a << 5) | (a >> 11); }

// ---- Comparisons, and what is chosen by them ----

static NOINLINE i32x4 compare(i32x4 a, i32x4 b)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b);
}

static NOINLINE u32x4 ucompare(u32x4 a, u32x4 b)
{
    return (u32x4)(a < b) + 2 * (u32x4)(a <= b) + 4 * (u32x4)(a > b) + 8 * (u32x4)(a >= b);
}

static NOINLINE i8x16 compare_bytes(i8x16 a, u8x16 b) { return (a < (i8x16)b) ^ ((u8x16)a < b) ^ (a == (i8x16)b); }
static NOINLINE i64x2 compare_longs(i64x2 a, u64x2 b) { return (a < (i64x2)b) + 2 * ((u64x2)a < b) + 4 * (a != (i64x2)b); }

static NOINLINE i32x4 compare_floats(f32x4 a, f32x4 b)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b);
}

static NOINLINE i64x2 compare_doubles(f64x2 a, f64x2 b)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b);
}

static NOINLINE i32x4 choose(i32x4 a, i32x4 b, i32x4 c) { i32x4 m = a > b; return (m & c) | (~m & (a - b)); }
static NOINLINE f32x4 choose_floats(f32x4 a, f32x4 b) { i32x4 m = a < b; return (f32x4)((m & (i32x4)(a * 2)) | (~m & (i32x4)(b - a))); }
static NOINLINE u8x16 choose_bytes(u8x16 a, u8x16 b) { u8x16 m = (u8x16)(a > b); return (m & (a - b)) | (~m & (b - a)); }
static NOINLINE i64x2 choose_longs(i64x2 a, i64x2 b) { i64x2 m = a == b; return (m & a) | (~m & (a ^ b)); }
static NOINLINE f64x4 choose_whole(int c, f64x4 a, f64x4 b) { return c ? a : b; }

// ---- Elements ----

static NOINLINE int element(i32x4 a, int at) { return a[at]; }
static NOINLINE i32x4 with_element(i32x4 a, int at, int value) { a[at] = value; return a; }
static NOINLINE unsigned char byte_at(u8x16 a, int at) { return a[at & 15]; }
static NOINLINE u8x16 with_byte(u8x16 a, int at, int value) { a[at & 15] = (unsigned char)value; return a; }
static NOINLINE double real_at(f64x4 a, int at) { return a[at]; }
static NOINLINE f32x4 from_four(float a, float b, float c, float d) { return (f32x4){ a, b, c, d }; }
static NOINLINE i64x2 from_two(long long a, long long b) { return (i64x2){ a, b }; }
static NOINLINE i16x8 all_of(short a) { return (i16x8){ a, a, a, a, a, a, a, a }; }
static NOINLINE f64x2 all_of_real(double a) { return (f64x2){ a, a }; }

// ---- Elements in another order ----

static NOINLINE i32x4 reverse(i32x4 a) { return __builtin_shufflevector(a, a, 3, 2, 1, 0); }
static NOINLINE i32x4 mix(i32x4 a, i32x4 b) { return __builtin_shufflevector(a, b, 0, 5, 2, 7); }
static NOINLINE u8x16 interleave(u8x16 a, u8x16 b)
{
    return __builtin_shufflevector(a, b, 0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23);
}

static NOINLINE u8x16 rotate_bytes(u8x16 a) { return __builtin_shufflevector(a, a, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4); }
static NOINLINE f32x4 spread(f32x4 a) { return __builtin_shufflevector(a, a, 2, 2, 2, 2); }
static NOINLINE f64x2 swap(f64x2 a, f64x2 b) { return __builtin_shufflevector(a, b, 3, 0); }
static NOINLINE i32x8 join(i32x4 a, i32x4 b) { return __builtin_shufflevector(a, b, 0, 1, 2, 3, 4, 5, 6, 7); }
static NOINLINE i32x4 upper(i32x8 a) { return __builtin_shufflevector(a, a, 4, 5, 6, 7); }
static NOINLINE i32x4 lower(i32x8 a) { return __builtin_shufflevector(a, a, 0, 1, 2, 3); }
static NOINLINE i32x4 third_quarter(i32x16 a) { return __builtin_shufflevector(a, a, 8, 9, 10, 11); }
static NOINLINE i32x8 turn(i32x8 a, i32x8 b) { return __builtin_shufflevector(a, b, 7, 8, 5, 10, 3, 12, 1, 14); }
static NOINLINE i32x4 odd_ones(i32x8 a) { return __builtin_shufflevector(a, a, 1, 3, 5, 7); }
static NOINLINE i32x16 four_times(i32x4 a) { return __builtin_shufflevector(a, a, 0, 1, 2, 3, 3, 2, 1, 0, 0, 0, 1, 1, 2, 2, 3, 3); }
static NOINLINE u8x8 low_bytes(u8x16 a) { return __builtin_shufflevector(a, a, 0, 2, 4, 6, 8, 10, 12, 14); }
static NOINLINE u8x16 widen_bytes(u8x4 a, u8x4 b) { return __builtin_shufflevector(a, b, 0, 4, 1, 5, 2, 6, 3, 7, 3, 2, 1, 0, 7, 6, 5, 4); }

// ---- Conversions ----

static NOINLINE i32x4 bytes_to_ints(u8x4 a) { return __builtin_convertvector(a, i32x4); }
static NOINLINE i32x16 bytes_to_ints_wide(i8x16 a) { return __builtin_convertvector(a, i32x16); }
static NOINLINE i64x4 ints_to_longs(i32x4 a) { return __builtin_convertvector(a, i64x4); }
static NOINLINE u64x2 shorts_to_longs(u16x2 a) { return __builtin_convertvector(a, u64x2); }
static NOINLINE i16x8 bytes_to_shorts(u8x8 a) { return __builtin_convertvector(a, i16x8); }
static NOINLINE u8x4 ints_to_bytes(i32x4 a) { return __builtin_convertvector(a, u8x4); }
static NOINLINE u8x16 ints_to_bytes_wide(i32x16 a) { return __builtin_convertvector(a, u8x16); }
static NOINLINE i32x4 longs_to_ints(i64x4 a) { return __builtin_convertvector(a, i32x4); }
static NOINLINE i16x4 longs_to_shorts(i64x4 a) { return __builtin_convertvector(a, i16x4); }
static NOINLINE f32x4 ints_to_floats(i32x4 a) { return __builtin_convertvector(a, f32x4); }
static NOINLINE f32x4 uints_to_floats(u32x4 a) { return __builtin_convertvector(a, f32x4); }
static NOINLINE f64x4 ints_to_doubles(i32x4 a) { return __builtin_convertvector(a, f64x4); }
static NOINLINE f64x2 longs_to_doubles(i64x2 a) { return __builtin_convertvector(a, f64x2); }
static NOINLINE f32x2 longs_to_floats(i64x2 a) { return __builtin_convertvector(a, f32x2); }
static NOINLINE f32x4 bytes_to_floats(u8x4 a) { return __builtin_convertvector(a, f32x4); }
static NOINLINE i32x4 floats_to_ints(f32x4 a) { return __builtin_convertvector(a, i32x4); }
static NOINLINE i64x2 doubles_to_longs(f64x2 a) { return __builtin_convertvector(a, i64x2); }
static NOINLINE i32x4 doubles_to_ints(f64x4 a) { return __builtin_convertvector(a, i32x4); }
static NOINLINE i64x2 floats_to_longs(f32x2 a) { return __builtin_convertvector(a, i64x2); }
static NOINLINE i16x4 floats_to_shorts(f32x4 a) { return __builtin_convertvector(a, i16x4); }
static NOINLINE f64x4 floats_to_doubles(f32x4 a) { return __builtin_convertvector(a, f64x4); }
static NOINLINE f32x4 doubles_to_floats(f64x4 a) { return __builtin_convertvector(a, f32x4); }

// The same bits as another type
static NOINLINE u8x16 as_bytes(i32x4 a) { return (u8x16)a; }
static NOINLINE i32x4 float_bits(f32x4 a) { return (i32x4)a; }
static NOINLINE f64x2 as_doubles(u64x2 a) { return (f64x2)a; }
static NOINLINE unsigned long long as_scalar(u8x8 a) { return (unsigned long long)a; }
static NOINLINE u8x8 from_scalar(unsigned long long a) { return (u8x8)a; }
static NOINLINE unsigned as_int(u8x4 a) { return (unsigned)a; }
static NOINLINE u16x2 from_int(unsigned a) { return (u16x2)a; }
static NOINLINE double as_double(i32x2 a) { return (double)(long long)a; }
static NOINLINE unsigned __int128 as_wide(u32x4 a) { return (unsigned __int128)a; }
static NOINLINE u16x8 from_wide(unsigned __int128 a) { return (u16x8)a; }

// ---- All elements as one, and operations by name ----

static NOINLINE long long sums(i32x4 a, u8x16 b, i64x2 c, i16x8 d, i32x16 e)
{
    return __builtin_reduce_add(a) + 3LL * __builtin_reduce_add(b) + 5 * __builtin_reduce_add(c) + 7LL * __builtin_reduce_add(d)
        + 11LL * __builtin_reduce_add(e);
}

static NOINLINE long long reductions(i32x4 a, u32x4 b, u8x4 c)
{
    return __builtin_reduce_mul(a) + 3LL * __builtin_reduce_and(b) + 5LL * __builtin_reduce_or(b) + 7LL * __builtin_reduce_xor(a)
        + 11LL * __builtin_reduce_max(a) + 13LL * __builtin_reduce_min(a) + 17LL * __builtin_reduce_max(b) + 19LL * __builtin_reduce_min(b)
        + 23LL * __builtin_reduce_add(c) + 29LL * __builtin_reduce_max(c);
}

static NOINLINE double real_reductions(f64x4 a, f32x4 b)
{
    return __builtin_reduce_max(a) + 2 * __builtin_reduce_min(a) + 3 * __builtin_reduce_max(b) + 5 * __builtin_reduce_min(b);
}

static NOINLINE i32x4 named(i32x4 a, i32x4 b)
{
    return __builtin_elementwise_max(a, b) - __builtin_elementwise_min(a, b) + __builtin_elementwise_abs(a);
}

static NOINLINE u16x8 named_unsigned(u16x8 a, u16x8 b)
{
    return __builtin_elementwise_max(a, b) ^ __builtin_elementwise_min(a, b) ^ __builtin_elementwise_add_sat(a, b)
        ^ __builtin_elementwise_sub_sat(a, b);
}

static NOINLINE i8x16 saturated(i8x16 a, i8x16 b) { return __builtin_elementwise_add_sat(a, b) ^ __builtin_elementwise_sub_sat(a, b); }
static NOINLINE u8x16 saturated_bytes(u8x16 a, u8x16 b) { return __builtin_elementwise_add_sat(a, b) - __builtin_elementwise_sub_sat(b, a); }
static NOINLINE i64x2 named_longs(i64x2 a, i64x2 b) { return __builtin_elementwise_max(a, b) + __builtin_elementwise_abs(b); }
static NOINLINE u32x4 bit_counts(u32x4 a) { return __builtin_elementwise_bitreverse(a) + (a >> 3); }
static NOINLINE u8x16 bit_counts_bytes(u8x16 a) { return __builtin_elementwise_bitreverse(a) ^ (a << 1); }

static NOINLINE f32x4 named_floats(f32x4 a, f32x4 b)
{
    return __builtin_elementwise_max(a, b) + __builtin_elementwise_min(a, b) * 2 + __builtin_elementwise_abs(a)
        + __builtin_elementwise_sqrt(__builtin_elementwise_abs(b));
}

static NOINLINE f64x2 rounded(f64x2 a)
{
    return __builtin_elementwise_floor(a) + 3 * __builtin_elementwise_ceil(a) + 5 * __builtin_elementwise_trunc(a)
        + 7 * __builtin_elementwise_roundeven(a) + 11 * __builtin_elementwise_rint(a) + 13 * __builtin_elementwise_round(a);
}

static NOINLINE f32x4 rounded_floats(f32x4 a)
{
    return __builtin_elementwise_floor(a) + 3 * __builtin_elementwise_ceil(a) + 5 * __builtin_elementwise_trunc(a)
        + 7 * __builtin_elementwise_nearbyint(a) + 13 * __builtin_elementwise_round(a);
}

static NOINLINE f64x2 fused(f64x2 a, f64x2 b, f64x2 c) { return __builtin_elementwise_fma(a, b, c); }
static NOINLINE f32x4 remainders(f32x4 a, f32x4 b) { return __builtin_elementwise_sqrt(a * a + b * b); }

// ---- Vectors wider than 128 bits, and narrower ----

static NOINLINE i32x8 wide(i32x8 a, i32x8 b) { return (a * b) + (a >> 3) - (b << 1) ^ (a < b); }
static NOINLINE i32x16 wider(i32x16 a, i32x16 b) { return (a + b) * 3 - (a & b) + (a > b); }
static NOINLINE f64x4 wide_reals(f64x4 a, f64x4 b) { return a * b - (a + b) / 4; }
static NOINLINE f32x8 wide_floats(f32x8 a, f32x8 b) { return (a - b) * (a + b); }
static NOINLINE i64x8 wider_longs(i64x8 a, i64x8 b) { return (a ^ b) + (a >> 4) * 3; }
static NOINLINE u8x32 wide_bytes(u8x32 a, u8x32 b) { return (a + b) ^ (a >> 1); }
static NOINLINE u16x32 wider_shorts(u16x32 a, u16x32 b) { return a * b + (b >> 2); }
static NOINLINE u8x4 narrow(u8x4 a, u8x4 b) { return (a + b) * (a ^ b) - (a >> 1); }
static NOINLINE u8x8 narrow_bytes(u8x8 a, u8x8 b) { u8x8 m = (u8x8)(a > b); return (m & (a - b)) | (~m & (b + a)); }
static NOINLINE i16x4 narrow_shorts(i16x4 a, i16x4 b) { return a * b - (b >> 2); }
static NOINLINE i32x2 narrow_ints(i32x2 a, i32x2 b) { return a / b + (a < b); }
static NOINLINE f32x2 narrow_floats(f32x2 a, f32x2 b) { return a / b + a; }

// ---- In memory ----

static NOINLINE void store(void *to, i32x4 a) { *(i32x4_anywhere *)to = a; }
static NOINLINE i32x4 load(const void *from) { return *(const i32x4_anywhere *)from; }
static NOINLINE void add_in_place(unsigned char *bytes, u8x16 by) { *(u8x16_anywhere *)bytes += by; }
static NOINLINE void scale(double *values, double by) { *(f64x4_anywhere *)values *= by; }
static NOINLINE void copy_wide(int *to, const int *from) { *(i32x16_anywhere *)to = *(const i32x16_anywhere *)from + 1; }
static NOINLINE void store_narrow(unsigned char *to, u8x4 a, u8x8 b) { *(u8x4 *)to = a; *(u8x8 *)(to + 4) = b; }
static NOINLINE u8x4 load_narrow(const unsigned char *from) { return *(const u8x4 *)from; }

static i32x4 kept = { 1, -2, 3, -4 };
static const f64x2 constants = { 0.5, -0.25 };
static NOINLINE i32x4 keep(i32x4 a) { i32x4 before = kept; kept = a + before; return before; }
static NOINLINE f64x2 with_constants(f64x2 a) { return a * constants + (f64x2){ 1.0, 2.0 }; }

// A vector that a loop carries around, and one that comes from one of two ways
static NOINLINE i32x4 accumulate(const int *values, int count)
{
    i32x4 sum = { 0, 0, 0, 0 }, step = { 1, 2, 3, 4 };
    for (int i = 0; i + 4 <= count; i += 4) {
        i32x4 v = load(values + i);
        if (i & 4) sum += v * step; else sum -= v ^ step;
        step += 1;
    }

    return sum;
}

// ---- Loops that the compiler makes vectors of ----
// (Of 8 elements at most: where the compiler is to keep the code small it numbers the elements in a vector of its
// own, of integers as wide as a pointer, and a vector of more than 512 bits is not compiled.)

static NOINLINE void saxpy(float *restrict y, const float *restrict x, float a, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) y[i] += a * x[i];
}

static NOINLINE int sum_bytes(const unsigned char *bytes, int count)
{
    int sum = 0;
#pragma clang loop vectorize(enable) vectorize_width(8) interleave_count(1)
    for (int i = 0; i < count; i++) sum += bytes[i];
    return sum;
}

static NOINLINE int count_matches(const unsigned char *bytes, int count, unsigned char wanted)
{
    int matches = 0;
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(2)
    for (int i = 0; i < count; i++) matches += bytes[i] == wanted;
    return matches;
}

static NOINLINE void clamp(int *restrict values, int count, int low, int high)
{
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) {
        int v = values[i];
        values[i] = v < low ? low : v > high ? high : v;
    }
}

static NOINLINE void to_upper(unsigned char *restrict text, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(8) interleave_count(1)
    for (int i = 0; i < count; i++) {
        unsigned char c = text[i];
        if (c >= 'a' && c <= 'z') text[i] = (unsigned char)(c - 32);
    }
}

static NOINLINE long long dot(const short *restrict a, const short *restrict b, int count)
{
    long long sum = 0;
#pragma clang loop vectorize(enable) vectorize_width(8) interleave_count(1)
    for (int i = 0; i < count; i++) sum += a[i] * b[i];
    return sum;
}

static NOINLINE int greatest(const int *values, int count)
{
    int most = values[0];
#pragma clang loop vectorize(enable) vectorize_width(8) interleave_count(1)
    for (int i = 1; i < count; i++) most = values[i] > most ? values[i] : most;
    return most;
}

static NOINLINE void widen(unsigned *restrict to, const unsigned char *restrict from, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(8) interleave_count(1)
    for (int i = 0; i < count; i++) to[i] = from[i] * 257u + (unsigned)i;
}

static NOINLINE void backwards(int *restrict to, const int *restrict from, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) to[i] = from[count - 1 - i] * 3;
}

static NOINLINE double mean_square(const double *values, int count)
{
    double sum = 0;
#pragma clang loop vectorize(enable) vectorize_width(2) interleave_count(1)
    for (int i = 0; i < count; i++) sum += values[i] * values[i];
    return sum / count;
}

static NOINLINE int any_negative(const int *values, int count)
{
    int found = 0;
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) found |= values[i] < 0;
    return found;
}

static NOINLINE void pairs(short *restrict to, const short *restrict from, int count)
{
    // Two that follow each other, exchanged: what is loaded is put in another order
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) {
        to[2 * i] = (short)(from[2 * i + 1] + 1);
        to[2 * i + 1] = (short)(from[2 * i] - 1);
    }
}

// Loops that ask what kind of number each is (normal, subnormal, a negative one, one that is none)
static NOINLINE int how_many_normal(const float *values, int count)
{
    int found = 0;
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) found += __builtin_isnormal(values[i]);
    return found;
}

static NOINLINE void flush_subnormal(double *restrict to, const double *restrict from, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(4) interleave_count(1)
    for (int i = 0; i < count; i++) to[i] = __builtin_isfpclass(from[i], 0x90) ? 7.0 : from[i];
}

static NOINLINE void kinds(int *restrict to, const float *restrict from, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(8) interleave_count(1)
    for (int i = 0; i < count; i++)
        to[i] = __builtin_isfpclass(from[i], 0x1c) | __builtin_isfpclass(from[i], 0x261) << 1 | __builtin_isfpclass(from[i], 0x108) << 2 |
            __builtin_isfpclass(from[i], 2) << 3;
}

void run(void)
{
    static const int ints_a[][4] = { { 1, -2, 3, -4 }, { 0x7FFFFFFF, -0x7FFFFFFF - 1, 0, -1 }, { 100000, 77, -99999, 12345678 } };
    static const int ints_b[][4] = { { 5, 6, -7, 8 }, { 2, -1, 0x7FFFFFFF, 1 }, { -3, 77, 1000, -12345678 } };

    for (int k = 0; k < 3; k++) {
        i32x4 a = load(ints_a[k]), b = load(ints_b[k]);
        EMIT_ALL(ints(a, b), 4);
        EMIT_ALL(uints((u32x4)a, (u32x4)b), 4);
        EMIT_ALL(compare(a, b), 4);
        EMIT_ALL(ucompare((u32x4)a, (u32x4)b), 4);
        EMIT_ALL(choose(a, b, a + b), 4);
        EMIT_ALL(named(a, b), 4);
        EMIT_ALL(reverse(a), 4);
        EMIT_ALL(mix(a, b), 4);
        EMIT_ALL(join(a, b), 8);
        EMIT_ALL(upper(join(a, b)), 4);
        EMIT_ALL(lower(join(b, a)), 4);
        EMIT_ALL(odd_ones(join(a, b)), 4);
        EMIT_ALL(turn(join(a, b), join(b, a)), 8);
        EMIT_ALL(four_times(a), 16);
        EMIT_ALL(third_quarter(four_times(b)), 4);
        EMIT_ALL(as_bytes(a), 16);
        EMIT_ALL(ints_to_longs(a), 4);
        EMIT_ALL(ints_to_bytes(a), 4);
        EMIT_REAL(ints_to_floats(a >> 8), 4);
        EMIT_REAL(uints_to_floats((u32x4)a >> 8), 4);
        EMIT_REAL(ints_to_doubles(a), 4);
        EMIT_ALL(bit_counts((u32x4)a), 4);
        EMIT_ALL(shift_all((u32x4)a, 5 + k), 4);
        EMIT_ALL(shift_each(a, (i32x4){ 1, 7, 13, 30 }), 4);
        EMIT_ALL(rotate_each((u32x4)a), 4);
        EMIT_ALL(rotate_by((u32x4)a, (u32x4)b), 4);
        EMIT_ALL(rotate_by((u32x4)b, (u32x4){ 0, 32, 31, 1 }), 4);
        EMIT_ALL(rotate_longs((u64x2){ (unsigned long long)a[0] << 30 | (unsigned)b[1], (unsigned long long)b[2] << 20 }, (u64x2){ (unsigned)k * 64, 13 + (unsigned)b[0] }), 2);
        EMIT_ALL(wide(join(a, b), join(b, b)), 8);
        EMIT_ALL(wider(four_times(a), four_times(b)), 16);
        emit((long long)(as_wide((u32x4)a) >> 64));
        emit((long long)as_wide((u32x4)b));
        EMIT_ALL(from_wide(as_wide((u32x4)a) * 3), 8);
        emit(reductions(a, (u32x4)b, ints_to_bytes(b)));
        for (int at = 0; at < 4; at++) {
            emit(element(a, at));
            EMIT_ALL(with_element(b, at, k - 7), 4);
        }

        i32x4 before = keep(a);
        EMIT_ALL(before, 4);
        EMIT_ALL(kept, 4);

        i32x4 divisor = b | 1;
        EMIT_ALL(divide(a >> 1, divisor + 2 * (divisor == -1)), 4);
        EMIT_ALL(udivide((u32x4)a, (u32x4)divisor), 4);
        EMIT_ALL(narrow_ints((i32x2){ a[0] >> 1, a[2] >> 1 }, (i32x2){ divisor[0] ^ (divisor[0] == -1), 7 }), 2);
    }

    // Bytes and shorts, from numbers that are made
    for (int k = 0; k < 3; k++) {
        u8x16 a, b;
        i16x8 c, d;
        i64x2 e, f;
        for (int i = 0; i < 16; i++) { a[i] = (unsigned char)next(); b[i] = (unsigned char)(next() >> 3); }
        for (int i = 0; i < 8; i++) { c[i] = (short)next(); d[i] = (short)(next() >> 5); }
        for (int i = 0; i < 2; i++) { e[i] = (long long)next() * next() - next(); f[i] = (long long)next() * next() ^ ((long long)next() << 40); }

        EMIT_ALL(bytes((i8x16)a, (i8x16)b), 16);
        EMIT_ALL(ubytes(a, b), 16);
        EMIT_ALL(shorts(c, d), 8);
        EMIT_ALL(ushorts((u16x8)c, (u16x8)d), 8);
        EMIT_ALL(longs(e, f), 2);
        EMIT_ALL(ulongs((u64x2)e, (u64x2)f), 2);
        EMIT_ALL(compare_bytes((i8x16)a, b), 16);
        EMIT_ALL(compare_longs(e, (u64x2)f), 2);
        EMIT_ALL(compare_longs(e, (u64x2)e), 2);
        EMIT_ALL(choose_bytes(a, b), 16);
        EMIT_ALL(choose_longs(e, f), 2);
        EMIT_ALL(choose_longs(e, from_two(e[0], f[1])), 2);
        EMIT_ALL(interleave(a, b), 16);
        EMIT_ALL(rotate_bytes(a), 16);
        EMIT_ALL(low_bytes(b), 8);
        EMIT_ALL(named_unsigned((u16x8)c, (u16x8)d), 8);
        EMIT_ALL(saturated((i8x16)a, (i8x16)b), 16);
        EMIT_ALL(saturated_bytes(a, b), 16);
        EMIT_ALL(named_longs(e, f), 2);
        EMIT_ALL(bit_counts_bytes(a), 16);
        EMIT_ALL(divide_shorts(c, d | 1), 8);
        EMIT_ALL(udivide_longs((u64x2)e, (u64x2)f | 1), 2);
        EMIT_ALL(rotate_shorts((u16x8)d), 8);
        EMIT_ALL(shift_each_short((u16x8)c, (u16x8){ 0, 1, 2, 3, 5, 8, 13, 15 }), 8);
        EMIT_ALL(shift_all_long(e, 3 + 7 * k), 2);
        EMIT_ALL(shift_all_bytes(a, 1 + 2 * k), 16);
        EMIT_ALL(bytes_to_ints_wide((i8x16)a), 16);
        EMIT_ALL(ints_to_bytes_wide(bytes_to_ints_wide((i8x16)b) * 77), 16);
        EMIT_ALL(bytes_to_shorts(low_bytes(a)), 8);
        EMIT_ALL(all_of(c[k]), 8);
        emit(sums(load(ints_a[k]), a, e, c, bytes_to_ints_wide((i8x16)b)));
        emit(byte_at(a, k + 9));
        EMIT_ALL(with_byte(b, 3 * k + 1, 200 + k), 16);
        emit((long long)as_scalar(low_bytes(a)));
        EMIT_ALL(from_scalar((unsigned long long)e[0]), 8);

        u8x4 small = { a[0], a[1], a[2], a[3] }, other = { b[4], b[5], b[6], b[7] };
        EMIT_ALL(narrow(small, other), 4);
        EMIT_ALL(narrow_bytes(low_bytes(a), low_bytes(b)), 8);
        EMIT_ALL(narrow_shorts((i16x4){ c[0], c[1], c[2], c[3] }, (i16x4){ d[0], d[1], d[2], d[3] }), 4);
        EMIT_ALL(widen_bytes(small, other), 16);
        EMIT_ALL(bytes_to_ints(small), 4);
        EMIT_REAL(bytes_to_floats(other), 4);
        emit(as_int(small));
        EMIT_ALL(from_int(as_int(other)), 2);
        EMIT_ALL(shorts_to_longs(from_int(as_int(small))), 2);

        i64x4 four = { e[0], f[0], e[1], f[1] };
        EMIT_ALL(longs_to_ints(four), 4);
        EMIT_ALL(longs_to_shorts(four), 4);
        EMIT_REAL(longs_to_doubles(e >> 20), 2);
        EMIT_REAL(longs_to_floats(f >> 30), 2);

        i64x8 eight = { e[0], f[0], e[1], f[1], f[1], e[0], f[0], e[1] }, more = { f[0], f[1], e[1], e[0], 1, -1, 0, 5 };
        EMIT_ALL(wider_longs(eight, more), 8);

        u8x32 many, others;
        u16x32 shorts_many, shorts_others;
        for (int i = 0; i < 32; i++) {
            many[i] = a[i & 15] ^ (unsigned char)i;
            others[i] = b[(i * 7) & 15];
            shorts_many[i] = (unsigned short)(c[i & 7] + i);
            shorts_others[i] = (unsigned short)(d[(i * 3) & 7] ^ (i << 8));
        }

        EMIT_ALL(wide_bytes(many, others), 32);
        EMIT_ALL(wider_shorts(shorts_many, shorts_others), 32);

        unsigned char buffer[40];
        for (int i = 0; i < 40; i++) buffer[i] = (unsigned char)(i * 5);
        add_in_place(buffer + 3, a);
        store_narrow(buffer + 21, other, low_bytes(b));
        EMIT_ALL(buffer, 40);
        EMIT_ALL(load_narrow(buffer + 5), 4);
    }

    // Floating point numbers
    static const float reals_a[][4] = { { 1.5f, -2.25f, 3.0f, 0.0f }, { 100.125f, -0.5f, 7.75f, -1024.0f }, { 2.5f, 3.5f, -2.5f, -3.5f } };
    static const float reals_b[][4] = { { 1.5f, 4.0f, -3.0f, 0.5f }, { -100.0f, 0.5f, 8.0f, 3.0f }, { 0.25f, -1.75f, 9.0f, 2.0f } };
    for (int k = 0; k < 3; k++) {
        f32x4 a = from_four(reals_a[k][0], reals_a[k][1], reals_a[k][2], reals_a[k][3]);
        f32x4 b = from_four(reals_b[k][0], reals_b[k][1], reals_b[k][2], reals_b[k][3]);
        f64x2 c = { reals_a[k][0] * 3.0, reals_b[k][1] / 8.0 }, d = { reals_b[k][2], reals_a[k][3] + 0.5 };
        f64x4 e = floats_to_doubles(a) * 1.5, f = floats_to_doubles(b) - 0.125;

        EMIT_REAL(floats(a, b), 4);
        EMIT_REAL(doubles(c, d), 2);
        EMIT_ALL(compare_floats(a, b), 4);
        EMIT_ALL(compare_doubles(c, d), 2);
        EMIT_ALL(compare_doubles(c, c), 2);
        EMIT_REAL(choose_floats(a, b), 4);
        EMIT_REAL(choose_whole(k & 1, e, f), 4);
        EMIT_REAL(named_floats(a, b), 4);
        EMIT_REAL(rounded(c), 2);
        EMIT_REAL(rounded(d * 0.5), 2);
        EMIT_REAL(rounded_floats(a), 4);
        EMIT_REAL(rounded_floats(b * 0.5f), 4);
        EMIT_REAL(fused(c, d, c + d), 2);
        EMIT_REAL(remainders(a, b), 4);
        EMIT_REAL(spread(a), 4);
        EMIT_REAL(swap(c, d), 2);
        EMIT_REAL(all_of_real(c[1]), 2);
        EMIT_REAL(with_constants(d), 2);
        EMIT_REAL(wide_reals(e, f), 4);
        EMIT_REAL(wide_floats(__builtin_shufflevector(a, b, 0, 1, 2, 3, 4, 5, 6, 7), __builtin_shufflevector(b, a, 7, 6, 5, 4, 3, 2, 1, 0)), 8);
        EMIT_REAL(narrow_floats((f32x2){ a[0], a[1] }, (f32x2){ b[1], b[3] + 1 }), 2);
        EMIT_REAL(doubles_to_floats(e), 4);
        EMIT_ALL(floats_to_ints(a * 100), 4);
        EMIT_ALL(doubles_to_longs(c * 1000000), 2);
        EMIT_ALL(doubles_to_ints(f * 1000), 4);
        EMIT_ALL(floats_to_longs((f32x2){ a[1] * 100000, b[3] }), 2);
        EMIT_ALL(floats_to_shorts(b * 10), 4);
        EMIT_ALL(float_bits(a), 4);
        EMIT_REAL(as_doubles((u64x2){ 0x3FF8000000000000ull, 0xC000000000000000ull }), 2);
        emit((long long)(as_double((i32x2){ k, 1 }) / 65536));
        emit((long long)(real_reductions(e, b) * 4096));
        emit((long long)(real_at(f, k) * 4096));

        double values[6] = { 1, 2, 3, 4, 5, 6 };
        scale(values + 1, c[0]);
        EMIT_REAL(values, 6);
    }

    // Loops
    static int numbers[70], results[70], wide_from[20], wide_to[20];
    static unsigned char text[75];
    static short small[64], other[64], exchanged[64];
    static float xs[37], ys[37];
    static double reals[19];
    static unsigned widened[50];
    for (int i = 0; i < 70; i++) numbers[i] = (int)(next() % 2001) - 1000;
    for (int i = 0; i < 75; i++) text[i] = (unsigned char)(next() % 96 + 32);
    for (int i = 0; i < 64; i++) { small[i] = (short)(next() % 601 - 300); other[i] = (short)(next() % 401 - 200); }
    for (int i = 0; i < 37; i++) { xs[i] = (float)(next() % 1000) / 8; ys[i] = (float)i / 4; }
    for (int i = 0; i < 19; i++) reals[i] = (double)(next() % 10000) / 16 - 300;
    for (int i = 0; i < 20; i++) wide_from[i] = i * i - 50;

    EMIT_ALL(accumulate(numbers, 70), 4);
    saxpy(ys, xs, 2.5f, 37);
    EMIT_REAL(ys, 37);
    for (int count = 0; count <= 75; count += 15) {
        emit(sum_bytes(text, count));
        emit(count_matches(text, count, text[7]));
    }

    emit(dot(small, other, 64));
    emit(dot(small + 1, other, 13));
    emit(greatest(numbers, 70));
    emit(greatest(numbers + 9, 5));
    emit((long long)(mean_square(reals, 19) * 256));
    emit(any_negative(numbers, 70));
    emit(any_negative(wide_from + 8, 12));
    clamp(numbers, 70, -250, 333);
    EMIT_ALL(numbers, 70);
    backwards(results, numbers, 70);
    EMIT_ALL(results, 70);
    backwards(results, numbers + 3, 6);
    EMIT_ALL(results, 8);
    to_upper(text, 75);
    EMIT_ALL(text, 75);
    widen(widened, text, 50);
    EMIT_ALL(widened, 50);
    pairs(exchanged, small, 32);
    EMIT_ALL(exchanged, 64);
    copy_wide(wide_to + 2, wide_from + 1);
    EMIT_ALL(wide_to, 20);

    int stored[6] = { 9, 9, 9, 9, 9, 9 };
    store(stored + 1, load(numbers + 2) + 1);
    EMIT_ALL(stored, 6);

    // (by their bits: each kind with both signs, and those next to where one kind ends)
    static const unsigned kinds_of_float[22] = {
        0x00000000, 0x80000000, 0x00000001, 0x80000001, 0x007fffff, 0x807fffff, 0x00800000, 0x80800000, 0x3fc00000, 0xc2280000, 0x7f7fffff,
        0xff7fffff, 0x7f800000, 0xff800000, 0x7f800001, 0xff800001, 0x7fbfffff, 0xffbfffff, 0x7fc00000, 0xffc00000, 0x7fffffff, 0xffffffff,
    };
    static const unsigned long long kinds_of_double[11] = {
        0, 0x8000000000000000ull, 1, 0x800fffffffffffffull, 0x0010000000000000ull, 0x8010000000000000ull, 0x4010000000000000ull,
        0xc020000000000000ull, 0x000fffffffffffffull, 0x3ff0000000000000ull, 0x8000000000000001ull,
    };
    float floats[22];
    double doubles[11];
    __builtin_memcpy(floats, kinds_of_float, sizeof(floats)), __builtin_memcpy(doubles, kinds_of_double, sizeof(doubles));
    int found[22];
    double flushed[11];
    emit(how_many_normal(floats, 22));
    emit(how_many_normal(xs, 37));
    kinds(found, floats, 22);
    EMIT_ALL(found, 22);
    flush_subnormal(flushed, doubles, 11);
    EMIT_REAL(flushed, 11);
}
