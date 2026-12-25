// Vectors of more bits than a type of the runtime has (512): of 1,024 bits and more, of odd numbers of elements, and
// of elements of 128 bits. Written with the vector types of the compiler, and as loops that it makes such vectors of.
extern void emit(long long value);

typedef unsigned char u8x16 __attribute__((vector_size(16)));
typedef unsigned char u8x32 __attribute__((vector_size(32)));
typedef unsigned char u8x64 __attribute__((vector_size(64)));
typedef signed char i8x64 __attribute__((vector_size(64)));
typedef signed char i8x16 __attribute__((vector_size(16)));
typedef unsigned char u8x128 __attribute__((vector_size(128)));
typedef signed char i8x128 __attribute__((vector_size(128)));
typedef unsigned short u16x64 __attribute__((vector_size(128)));
typedef short i16x16 __attribute__((vector_size(32)));
typedef int i32x4 __attribute__((vector_size(16)));
typedef int i32x16 __attribute__((vector_size(64)));
typedef int i32x32 __attribute__((vector_size(128)));
typedef unsigned u32x32 __attribute__((vector_size(128)));
typedef int i32x64 __attribute__((vector_size(256)));
typedef long long i64x8 __attribute__((vector_size(64)));
typedef long long i64x16 __attribute__((vector_size(128)));
typedef unsigned long long u64x16 __attribute__((vector_size(128)));
typedef long long i64x64 __attribute__((vector_size(512)));
typedef float f32x16 __attribute__((vector_size(64)));
typedef float f32x32 __attribute__((vector_size(128)));
typedef double f64x16 __attribute__((vector_size(128)));

// (numbers of elements that are no power of two have a type of the extension of their own)
typedef int i32x20 __attribute__((ext_vector_type(20)));
typedef long long i64x20 __attribute__((ext_vector_type(20)));
typedef unsigned char u8x80 __attribute__((ext_vector_type(80)));

typedef unsigned __int128 u128x2 __attribute__((vector_size(32)));
typedef __int128 i128x4 __attribute__((vector_size(64)));

typedef i64x16 i64x16_anywhere __attribute__((aligned(1)));
typedef u8x128 u8x128_anywhere __attribute__((aligned(1)));

#define NOINLINE __attribute__((noinline))
#define EMIT_ALL(v, n) do { for (int emit_i = 0; emit_i < (n); emit_i++) emit((long long)(v)[emit_i]); } while (0)
#define EMIT_REAL(v, n) do { for (int emit_i = 0; emit_i < (n); emit_i++) emit((long long)((v)[emit_i] * 4096.0)); } while (0)

static unsigned state = 54321;

static NOINLINE unsigned next(void)
{
    state = state * 1103515245u + 12345u;
    return state >> 8;
}

// ---- By elements ----

static NOINLINE void longs(i64x16 *to, const i64x16 *a, const i64x16 *b) { *to = (*a * *b) + (*a >> 7) - (*b << 9) ^ -*a; }
static NOINLINE void ulongs(u64x16 *to, const u64x16 *a, const u64x16 *b) { *to = *a / (*b | 1) + *a % (*b | 1) + (*a >> 3); }
static NOINLINE void ints(i32x64 *to, const i32x64 *a, const i32x64 *b) { *to = (*a + *b) * (*a - *b) ^ (*a & ~*b) ^ (*a | *b); }
static NOINLINE void bytes(u8x128 *to, const u8x128 *a, const u8x128 *b) { *to = (*a + *b) ^ (*a >> 3) ^ (*b << 1); }
static NOINLINE void shorts(u16x64 *to, const u16x64 *a, const u16x64 *b) { *to = *a * *b - (*b >> 2); }
static NOINLINE void floats(f32x32 *to, const f32x32 *a, const f32x32 *b) { *to = (*a + *b) * (*a - *b) / (*b * *b + 3.5f) - -*a; }
static NOINLINE void doubles(f64x16 *to, const f64x16 *a, const f64x16 *b) { *to = (*a + *b) * (*a - *b) / (*b * *b + 3.5) - -*a; }
static NOINLINE void odd(i32x20 *to, const i32x20 *a, const i32x20 *b) { *to = (*a ^ *b) * 7 - (*b >> 1); }
static NOINLINE void shift_all(i64x16 *to, const i64x16 *a, int by) { *to = (*a >> by) - (*a << by); }
static NOINLINE void shift_each(i64x16 *to, const i64x16 *a, const i64x16 *by) { *to = (*a >> (*by & 63)) ^ (*a << (*by & 31)); }
static NOINLINE void rotate(u32x32 *to, const u32x32 *a) { *to = (*a << 7) | (*a >> 25); }

static NOINLINE void named(i64x16 *to, const i64x16 *a, const i64x16 *b)
{
    *to = __builtin_elementwise_max(*a, *b) - __builtin_elementwise_min(*a, *b) + __builtin_elementwise_abs(*a)
        + __builtin_elementwise_bitreverse(*b);
}

static NOINLINE void saturated(u8x128 *to, const u8x128 *a, const u8x128 *b)
{
    *to = __builtin_elementwise_add_sat(*a, *b) ^ __builtin_elementwise_sub_sat(*a, *b);
}

static NOINLINE void named_reals(f64x16 *to, const f64x16 *a, const f64x16 *b)
{
    *to = __builtin_elementwise_floor(*a) + 3 * __builtin_elementwise_sqrt(__builtin_elementwise_abs(*b))
        + __builtin_elementwise_fma(*a, *b, *a) + __builtin_elementwise_copysign(*a, *b) + 5 * __builtin_elementwise_round(*b);
}

// ---- Comparisons, and what is chosen by them ----

static NOINLINE void compare(i64x16 *to, const i64x16 *a, const i64x16 *b)
{
    *to = (*a < *b) + 2 * (*a <= *b) + 4 * (*a == *b) + 8 * (i64x16)((u64x16)*a > (u64x16)*b) + 16 * (*a != *b);
}

static NOINLINE void compare_reals(i64x16 *to, const f64x16 *a, const f64x16 *b) { *to = (*a < *b) + 2 * (*a >= *b) + 4 * (*a != *b); }
static NOINLINE void choose(i64x16 *to, const i64x16 *a, const i64x16 *b) { i64x16 m = *a > *b; *to = (m & (*a - *b)) | (~m & (*b + 1)); }
static NOINLINE void choose_bytes(u8x128 *to, const u8x128 *a, const u8x128 *b) { u8x128 m = (u8x128)(*a > *b); *to = (m & *a) | (~m & *b); }
static NOINLINE void choose_whole(i64x16 *to, int c, const i64x16 *a, const i64x16 *b) { *to = c ? *a : *b; }

// (all truth values of a comparison as one, and as numbers)
static NOINLINE int any_less(const i64x16 *a, const i64x16 *b) { return __builtin_reduce_or(*a < *b) != 0; }
static NOINLINE int all_less(const i64x16 *a, const i64x16 *b) { return __builtin_reduce_and(*a < *b) != 0; }
static NOINLINE int any_equal(const u8x128 *a, const u8x128 *b) { return __builtin_reduce_or(*a == *b) != 0; }
static NOINLINE long long how_many(const i64x16 *a, const i64x16 *b) { return -__builtin_reduce_add(*a < *b); }
static NOINLINE int how_many_wides(const i128x4 *a, const i128x4 *b) { return (int)-__builtin_reduce_add(*a < *b); }
static NOINLINE void truth_as_real(f64x16 *to, const i64x16 *a, const i64x16 *b) { *to = __builtin_convertvector((*a < *b) & (*a != 5), f64x16); }

static NOINLINE void marks_as_reals(double *restrict to, float *restrict narrow, const long long *restrict a, const long long *restrict b)
{
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < 64; i++) { to[i] = a[i] < b[i]; narrow[i] = a[i] > b[i] && b[i] != 7; }
}

// (what is compared is wider than what is chosen, and the other way around)
static NOINLINE void choose_narrower(int *restrict to, const long long *restrict a, const long long *restrict b)
{
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < 64; i++) to[i] = a[i] < b[i] ? i : -i;
}

static NOINLINE void choose_wider(long long *restrict to, const signed char *restrict a, const signed char *restrict b)
{
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < 64; i++) to[i] = a[i] < b[i] ? to[i] + 1 : (long long)i << 33;
}

// ---- Elements ----

static NOINLINE long long element(const i64x16 *a, int at) { return (*a)[at]; }
static NOINLINE long long fixed_elements(const i64x16 *a) { return (*a)[0] + 3 * (*a)[7] + 5 * (*a)[8] + 7 * (*a)[15]; }
static NOINLINE int byte_at(const u8x80 *a, int at) { return (*a)[at]; }
static NOINLINE void with_element(i64x16 *to, const i64x16 *a, int at, long long value) { i64x16 r = *a; r[at] = value; r[3] = value + 1; r[12] = value + 2; *to = r; }
static NOINLINE void all_of(i64x16 *to, long long a) { *to = (i64x16){ 0 } + a; }

// ---- Elements in another order ----

static NOINLINE void reverse(i64x16 *to, const i64x16 *a)
{
    *to = __builtin_shufflevector(*a, *a, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0);
}

static NOINLINE void mix(i64x16 *to, const i64x16 *a, const i64x16 *b)
{
    *to = __builtin_shufflevector(*a, *b, 0, 16, 1, 17, 31, 15, 30, 14, 5, 5, 5, 21, 21, 8, 9, 10);
}

static NOINLINE void joined(i32x32 *to, const i32x16 *a, const i32x16 *b)
{
    *to = __builtin_shufflevector(*a, *b, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);
}

static NOINLINE void second_half(i64x8 *to, const i64x16 *a) { *to = __builtin_shufflevector(*a, *a, 8, 9, 10, 11, 12, 13, 14, 15); }
static NOINLINE void middle(i64x8 *to, const i64x16 *a) { *to = __builtin_shufflevector(*a, *a, 5, 6, 7, 8, 9, 10, 11, 12); }
static NOINLINE void one_everywhere(i32x32 *to, const i32x32 *a)
{
    *to = __builtin_shufflevector(*a, *a, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21, 21);
}

static NOINLINE void every_eighth(u8x16 *to, const u8x128 *a)
{
    *to = __builtin_shufflevector(*a, *a, 3, 11, 19, 27, 35, 43, 51, 59, 67, 75, 83, 91, 99, 107, 115, 123);
}

static NOINLINE void interleaved(u8x128 *to, const u8x64 *a, const u8x64 *b)
{
    *to = __builtin_shufflevector(*a, *b,
        0, 64, 1, 65, 2, 66, 3, 67, 4, 68, 5, 69, 6, 70, 7, 71, 8, 72, 9, 73, 10, 74, 11, 75, 12, 76, 13, 77, 14, 78, 15, 79,
        16, 80, 17, 81, 18, 82, 19, 83, 20, 84, 21, 85, 22, 86, 23, 87, 24, 88, 25, 89, 26, 90, 27, 91, 28, 92, 29, 93, 30, 94, 31, 95,
        32, 96, 33, 97, 34, 98, 35, 99, 36, 100, 37, 101, 38, 102, 39, 103, 40, 104, 41, 105, 42, 106, 43, 107, 44, 108, 45, 109, 46, 110, 47, 111,
        48, 112, 49, 113, 50, 114, 51, 115, 52, 116, 53, 117, 54, 118, 55, 119, 56, 120, 57, 121, 58, 122, 59, 123, 60, 124, 61, 125, 62, 126, 63, 127);
}

// ---- Conversions ----

static NOINLINE void bytes_to_longs(i64x16 *to, const i8x16 *a) { *to = __builtin_convertvector(*a, i64x16); }
static NOINLINE void ubytes_to_longs(i64x64 *to, const u8x64 *a) { *to = __builtin_convertvector(*a, i64x64); }
static NOINLINE void ints_to_longs(i64x16 *to, const i32x16 *a) { *to = __builtin_convertvector(*a, i64x16); }
static NOINLINE void longs_to_bytes(i8x16 *to, const i64x16 *a) { *to = __builtin_convertvector(*a, i8x16); }
static NOINLINE void longs_to_ints(i32x16 *to, const i64x16 *a) { *to = __builtin_convertvector(*a, i32x16); }
static NOINLINE void longs_to_many_bytes(i8x64 *to, const i64x64 *a) { *to = __builtin_convertvector(*a, i8x64); }
static NOINLINE void shorts_to_doubles(f64x16 *to, const i16x16 *a) { *to = __builtin_convertvector(*a, f64x16); }
static NOINLINE void floats_to_doubles(f64x16 *to, const f32x16 *a) { *to = __builtin_convertvector(*a, f64x16); }
static NOINLINE void doubles_to_floats(f32x16 *to, const f64x16 *a) { *to = __builtin_convertvector(*a, f32x16); }
static NOINLINE void doubles_to_ints(i32x16 *to, const f64x16 *a) { *to = __builtin_convertvector(*a, i32x16); }
static NOINLINE void floats_to_ints(i32x32 *to, const f32x32 *a) { *to = __builtin_convertvector(*a, i32x32); }
static NOINLINE void odd_to_longs(i64x20 *to, const i32x20 *a) { *to = __builtin_convertvector(*a, i64x20); }
static NOINLINE void odd_to_ints(i32x20 *to, const i64x20 *a) { *to = __builtin_convertvector(*a, i32x20); }

// The same bits as another type
static NOINLINE void as_bytes(u8x128 *to, const i64x16 *a, const u8x128 *b) { *to = (u8x128)*a + *b; }
static NOINLINE void as_doubles(f64x16 *to, const u64x16 *a) { *to = (f64x16)(*a & 0x3FFFFFFFFFFFFFFFull | 0x3FF0000000000000ull) * 2; }

// ---- All elements as one ----

static NOINLINE long long sums(const i64x16 *a, const i32x64 *b, const u8x128 *c)
{
    return __builtin_reduce_add(*a) + 3LL * __builtin_reduce_add(*b) + 5LL * __builtin_reduce_add(*c);
}

static NOINLINE long long reductions(const i64x16 *a, const u64x16 *b, const i32x20 *c)
{
    return __builtin_reduce_mul(*a) + 3 * (long long)__builtin_reduce_and(*b) + 5 * (long long)__builtin_reduce_or(*b)
        + 7 * __builtin_reduce_xor(*a) + 11 * __builtin_reduce_max(*a) + 13 * __builtin_reduce_min(*a)
        + 17 * (long long)__builtin_reduce_max(*b) + 19 * (long long)__builtin_reduce_min(*b)
        + 23LL * __builtin_reduce_add(*c) + 29LL * __builtin_reduce_max(*c) + 31LL * __builtin_reduce_xor(*c);
}

static NOINLINE double real_reductions(const f64x16 *a, const f32x32 *b)
{
    return __builtin_reduce_max(*a) + 2 * __builtin_reduce_min(*a) + 3 * __builtin_reduce_max(*b) + 5 * __builtin_reduce_min(*b);
}

// ---- Passed and returned, in structures, and in memory ----

static NOINLINE i64x16 passed(i64x16 a, int by, i64x16 b) { return a * by + b; }
static NOINLINE u8x80 passed_odd(u8x80 a, u8x80 b) { return a + b * 3; }

struct holder { int tag; i64x16 wide; char last; };
static NOINLINE struct holder held(struct holder h) { h.wide += h.tag; h.last++; return h; }

static i64x16 kept = { 1, -2, 3, -4, 5, -6, 7, -8, 9, -10, 11, -12, 13, -14, 15, -16 };
static const f64x16 constants = { 0.5, -0.25, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14 };
static int places[4];
static int *const pointers[16] = {
    places, places + 1, places + 2, places + 3, places, places, places, places,
    places + 3, places + 2, places + 1, places, 0, 0, 0, places + 1,
};

static NOINLINE void keep(i64x16 *to, const i64x16 *a) { *to = kept; kept = *a + kept; }
static NOINLINE void with_constants(f64x16 *to, const f64x16 *a) { *to = *a * constants + 1.5; }
static NOINLINE void unaligned(void *to, const void *from) { *(i64x16_anywhere *)to = *(const i64x16_anywhere *)from + 1; }
static NOINLINE void through_volatile(volatile i64x16 *to, const volatile i64x16 *from) { *to = *from * 3; }
static NOINLINE void copy_pointers(int **to) { for (int i = 0; i < 16; i++) to[i] = pointers[i]; }

// One that a loop carries around, and one that comes from one of two ways
static NOINLINE void accumulate(i64x16 *to, const long long *values, int count)
{
    i64x16 sum = { 0 }, step = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
    for (int i = 0; i + 16 <= count; i += 16) {
        i64x16 v = *(const i64x16_anywhere *)(values + i);
        if (i & 16) sum += v * step; else sum -= v ^ step;
        step += 1;
    }

    *to = sum;
}

// ---- Elements of 128 bits ----

static NOINLINE void wides(u128x2 *to, const u128x2 *a, const u128x2 *b) { *to = (*a * *b) + (*a >> 13) - (*b << 5); }
static NOINLINE void more_wides(i128x4 *to, const i128x4 *a, const i128x4 *b) { *to = (*a > *b) + (*a ^ -*b); }
static NOINLINE void longs_as_wides(i128x4 *to, const i64x8 *a) { *to = (i128x4)*a + 1; }
static NOINLINE void wides_as_longs(i64x8 *to, const i128x4 *a) { *to = (i64x8)(*a + 1); }

// ---- Loops that the compiler makes vectors of ----

static NOINLINE long long sum_products(const unsigned char *a, const short *b, int count)
{
    long long sum = 0;
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(2)
    for (int i = 0; i < count; i++) sum += (long long)a[i] * b[i] * i;
    return sum;
}

static NOINLINE void number(long long *to, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < count; i++) to[i] = (long long)i * i - 7 * i;
}

static NOINLINE void copy_marked(unsigned char *restrict to, const unsigned char *restrict from, int count)
{
    // (where the code is to stay small, the elements are numbered in a vector of 64 bits each)
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < count; i++) if (from[i] & 1) to[i] = from[i];
}

static NOINLINE void split_fours(unsigned char *restrict to, const unsigned char *restrict from, int count)
{
    // Pixels of four bytes to planes, and the sum of each
#pragma clang loop vectorize(enable) vectorize_width(32) interleave_count(1)
    for (int i = 0; i < count; i++) {
        to[i] = from[4 * i + 2];
        to[i + 200] = from[4 * i];
        to[i + 400] = (unsigned char)(from[4 * i + 1] + from[4 * i + 3]);
    }
}

static NOINLINE void join_threes(short *restrict to, const short *restrict from, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < count; i++) {
        to[3 * i] = from[i];
        to[3 * i + 1] = (short)(from[i] + i);
        to[3 * i + 2] = (short)-from[i];
    }
}

static NOINLINE double sum_reals(const float *values, int count)
{
#pragma clang fp reassociate(on)
    double sum = 0;
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < count; i++) sum += (double)values[i] * i;
    return sum;
}

static NOINLINE int any_above(const long long *values, int count, long long limit)
{
    int found = 0;
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < count; i++) found |= values[i] > limit;
    return found;
}

static NOINLINE void address_each(int **restrict to, int *base, const int *restrict at, int count)
{
#pragma clang loop vectorize(enable) vectorize_width(16) interleave_count(1)
    for (int i = 0; i < count; i++) to[i] = base + at[i];
}

static i64x16 a, b, r;
static u8x128 c, d, s;
static i32x64 e, f, t;
static f64x16 g, h, u;
static f32x32 j, k, v;
static u16x64 l, m, w;
static i64x64 many;
static struct holder holder;
static long long numbers[80], results[80];
static int narrow[80], *addresses[40];
static unsigned char text[900], split[700];
static short words[80], joined_words[240];
static float reals[70], less_precise[64];
static double truths[64];

void run(void)
{
    for (int round = 0; round < 2; round++) {
        for (int i = 0; i < 16; i++) {
            a[i] = ((long long)next() << 32 ^ next()) - ((long long)next() << 40);
            b[i] = i % 5 == 0 ? a[i] : (long long)next() * next() - ((long long)next() << 39);
            g[i] = (int)(next() % 4001) / 8.0 - 250;
            h[i] = i % 5 == 1 ? g[i] : (int)(next() % 4001) / 16.0 - 125;
        }

        for (int i = 0; i < 128; i++) { c[i] = (unsigned char)next(); d[i] = (unsigned char)(next() >> 3); }
        for (int i = 0; i < 64; i++) { e[i] = (int)next() - (1 << 23); f[i] = (int)next() * 77; l[i] = (unsigned short)next(); m[i] = (unsigned short)next(); }
        for (int i = 0; i < 32; i++) { j[i] = (int)(next() % 4001) / 8.0f - 250; k[i] = (int)(next() % 4001) / 16.0f - 125; }

        longs(&r, &a, &b); EMIT_ALL(r, 16);
        ulongs((u64x16 *)&r, (const u64x16 *)&a, (const u64x16 *)&b); EMIT_ALL(r, 16);
        ints(&t, &e, &f); EMIT_ALL(t, 64);
        bytes(&s, &c, &d); EMIT_ALL(s, 128);
        shorts(&w, &l, &m); EMIT_ALL(w, 64);
        floats(&v, &j, &k); EMIT_REAL(v, 32);
        doubles(&u, &g, &h); EMIT_REAL(u, 16);
        i32x20 o, p, q;
        for (int i = 0; i < 20; i++) { o[i] = e[i]; p[i] = f[i + 20]; }
        odd(&q, &o, &p); EMIT_ALL(q, 20);
        shift_all(&r, &a, 5 + 20 * round); EMIT_ALL(r, 16);
        shift_each(&r, &a, &b); EMIT_ALL(r, 16);
        rotate((u32x32 *)&s, (const u32x32 *)&c); EMIT_ALL(s, 128);
        named(&r, &a, &b); EMIT_ALL(r, 16);
        saturated(&s, &c, &d); EMIT_ALL(s, 128);
        named_reals(&u, &g, &h); EMIT_REAL(u, 16);

        compare(&r, &a, &b); EMIT_ALL(r, 16);
        compare_reals(&r, &g, &h); EMIT_ALL(r, 16);
        choose(&r, &a, &b); EMIT_ALL(r, 16);
        choose_bytes(&s, &c, &d); EMIT_ALL(s, 128);
        choose_whole(&r, round, &a, &b); EMIT_ALL(r, 16);
        r = a + 1;
        emit(any_less(&a, &b)); emit(any_less(&a, &a)); emit(any_less(&r, &a)); emit(all_less(&a, &b)); emit(all_less(&a, &r));
        r[13] = a[13];
        emit(all_less(&a, &r)); emit(any_less(&r, &a)); emit(how_many(&a, &b)); emit(how_many(&a, &r));
        s = c + 1;
        emit(any_equal(&c, &s)); s[101] = c[101]; emit(any_equal(&c, &s));
        truth_as_real(&u, &a, &b); EMIT_REAL(u, 16);

        for (int at = 0; at < 16; at++) emit(element(&a, at));
        emit(fixed_elements(&b));
        u8x80 y, z;
        for (int i = 0; i < 80; i++) { y[i] = c[i]; z[i] = d[i + 7]; }
        for (int at = 0; at < 80; at += 3) emit(byte_at(&y, at));
        with_element(&r, &a, 9 - 4 * round, 77); EMIT_ALL(r, 16);
        all_of(&r, a[3]); EMIT_ALL(r, 16);

        reverse(&r, &a); EMIT_ALL(r, 16);
        mix(&r, &a, &b); EMIT_ALL(r, 16);
        joined((i32x32 *)&s, (const i32x16 *)&e, (const i32x16 *)&f); EMIT_ALL(s, 128);
        second_half((i64x8 *)&r, &a); EMIT_ALL(r, 8);
        middle((i64x8 *)&r, &b); EMIT_ALL(r, 8);
        one_everywhere((i32x32 *)&s, (const i32x32 *)&c); EMIT_ALL(s, 128);
        every_eighth((u8x16 *)&s, &c); EMIT_ALL(s, 16);
        interleaved(&s, (const u8x64 *)&c, (const u8x64 *)&d); EMIT_ALL(s, 128);

        bytes_to_longs(&r, (const i8x16 *)&c); EMIT_ALL(r, 16);
        ubytes_to_longs(&many, (const u8x64 *)&d); EMIT_ALL(many, 64);
        ints_to_longs(&r, (const i32x16 *)&e); EMIT_ALL(r, 16);
        longs_to_bytes((i8x16 *)&s, &a); EMIT_ALL(s, 16);
        longs_to_ints((i32x16 *)&s, &b); EMIT_ALL(s, 64);
        many = many * 1000003;
        longs_to_many_bytes((i8x64 *)&s, &many); EMIT_ALL(s, 64);
        shorts_to_doubles(&u, (const i16x16 *)&l); EMIT_REAL(u, 16);
        floats_to_doubles(&u, (const f32x16 *)&j); EMIT_REAL(u, 16);
        doubles_to_floats((f32x16 *)&v, &g); EMIT_REAL(v, 16);
        doubles_to_ints((i32x16 *)&t, &h); EMIT_ALL(t, 16);
        floats_to_ints((i32x32 *)&t, &k); EMIT_ALL(t, 32);
        i64x20 x;
        odd_to_longs(&x, &o); EMIT_ALL(x, 20);
        odd_to_ints(&q, &x); EMIT_ALL(q, 20);
        as_bytes(&s, &a, &c); EMIT_ALL(s, 128);
        as_doubles(&u, (const u64x16 *)&b); EMIT_REAL(u, 16);

        emit(sums(&a, &e, &c));
        emit(reductions(&a, (const u64x16 *)&b, &o));
        emit((long long)(real_reductions(&g, &j) * 4096));

        r = passed(a, 3 + round, b); EMIT_ALL(r, 16);
        y = passed_odd(y, z); EMIT_ALL(y, 80);
        holder.tag = round + 5; holder.wide = b; holder.last = 3;
        holder = held(holder); EMIT_ALL(holder.wide, 16); emit(holder.last);
        keep(&r, &a); EMIT_ALL(r, 16); EMIT_ALL(kept, 16);
        with_constants(&u, &g); EMIT_REAL(u, 16);
        unaligned(text + 3, text + 1 + round); unaligned(text + 200, &a); EMIT_ALL(text, 330);
        through_volatile(&r, &b); EMIT_ALL(r, 16);
        copy_pointers(addresses);
        for (int i = 0; i < 16; i++) emit(addresses[i] ? addresses[i] - places : -1);

        u128x2 wide_a = { (unsigned __int128)(unsigned long long)a[0] << 60 | (unsigned)e[1], (unsigned __int128)b[1] * 12345 }, wide_b = { 77, (unsigned __int128)a[2] << 50 }, wide_r;
        wides(&wide_r, &wide_a, &wide_b);
        for (int i = 0; i < 2; i++) { emit((long long)wide_r[i]); emit((long long)(wide_r[i] >> 64)); }
        i128x4 more_a, more_b, more_r;
        longs_as_wides(&more_a, (const i64x8 *)&a); longs_as_wides(&more_b, (const i64x8 *)&b);
        more_wides(&more_r, &more_a, &more_b);
        for (int i = 0; i < 4; i++) { emit((long long)more_r[i]); emit((long long)(more_r[i] >> 64)); }
        wides_as_longs((i64x8 *)&r, &more_r); EMIT_ALL(r, 8);
        emit(how_many_wides(&more_a, &more_b)); emit(how_many_wides(&more_r, &more_a));

        for (int i = 0; i < 80; i++) { numbers[i] = i % 7 ? (long long)next() - (1 << 23) : i; words[i] = (short)next(); }
        accumulate(&r, numbers, 80); EMIT_ALL(r, 16);
        for (int i = 0; i < 900; i++) text[i] = (unsigned char)(next() >> 4);
        for (int i = 0; i < 70; i++) reals[i] = (int)(next() % 1001) / 4.0f - 100;
        for (int i = 0; i < 80; i++) results[i] = i % 3 ? i : -i;
        choose_narrower(narrow, numbers, results); EMIT_ALL(narrow, 64);
        marks_as_reals(truths, less_precise, numbers, results); EMIT_REAL(truths, 64); EMIT_REAL(less_precise, 64);
        choose_wider(results, (const signed char *)text, (const signed char *)text + 100); EMIT_ALL(results, 64);
        emit(sum_products(text, words, 77));
        number(results, 75 + round); EMIT_ALL(results, 80);
        copy_marked(split, text, 90); EMIT_ALL(split, 90);
        split_fours(split, text, 197); EMIT_ALL(split, 700);
        join_threes(joined_words, words, 75); EMIT_ALL(joined_words, 225);
        emit((long long)(sum_reals(reals, 67) * 4096));
        emit(any_above(numbers, 79, 1 << 28)); emit(any_above(numbers, 79, (1 << 22) * round));
        for (int i = 0; i < 40; i++) narrow[i] = (i * 13) % 70;
        address_each(addresses, narrow, narrow, 40);
        for (int i = 0; i < 40; i++) emit(addresses[i] - narrow);
    }
}
