// The functions of C's <math.h> that a compiler makes intrinsics of where a call of one sets no errno. Those that
// are exact (a square root, a rounding, a product and a sum rounded once) are shown to the last bit; of the others
// the last digits are not the same in every library, so they are shown to nine digits.
extern void emit(long long value);

static __attribute__((noinline)) long long bits(double d)
{
    union { double d; long long l; } u = { d };
    return d != d ? -1 : u.l;
}

static __attribute__((noinline)) long long bitsf(float f)
{
    union { float f; int i; } u = { f };
    return f != f ? -1 : u.i;
}

static __attribute__((noinline)) long long near(double d)
{
    if (d != d) return -999;
    if (d > 1e9) return 998;
    if (d < -1e9) return -998;
    return (long long)(d * 1e9 + (d < 0 ? -0.5 : 0.5));
}

static __attribute__((noinline)) long long nearf(float f)
{
    if (f != f) return -999;
    if (f > 1e4f) return 998;
    if (f < -1e4f) return -998;
    return (long long)(f * 1e4f + (f < 0 ? -0.5f : 0.5f));
}

#define UNARY(name) \
    static __attribute__((noinline)) double d_##name(double x) { return __builtin_##name(x); } \
    static __attribute__((noinline)) float f_##name(float x) { return __builtin_##name##f(x); }
#define BINARY(name) \
    static __attribute__((noinline)) double d_##name(double x, double y) { return __builtin_##name(x, y); } \
    static __attribute__((noinline)) float f_##name(float x, float y) { return __builtin_##name##f(x, y); }

UNARY(sqrt) UNARY(fabs) UNARY(floor) UNARY(ceil) UNARY(trunc) UNARY(round) UNARY(rint) UNARY(nearbyint) UNARY(roundeven)
BINARY(copysign) BINARY(fmin) BINARY(fmax) BINARY(fmod)
UNARY(sin) UNARY(cos) UNARY(exp) UNARY(exp2) UNARY(log) UNARY(log2) UNARY(log10)
BINARY(pow)

static __attribute__((noinline)) double d_fma(double x, double y, double z) { return __builtin_fma(x, y, z); }
static __attribute__((noinline)) float f_fma(float x, float y, float z) { return __builtin_fmaf(x, y, z); }
static __attribute__((noinline)) double d_powi(double x, int n) { return __builtin_powi(x, n); }
static __attribute__((noinline)) float f_powi(float x, int n) { return __builtin_powif(x, n); }
static __attribute__((noinline)) double d_ldexp(double x, int n) { return __builtin_ldexp(x, n); }
static __attribute__((noinline)) float f_ldexp(float x, int n) { return __builtin_ldexpf(x, n); }
static __attribute__((noinline)) long long d_llrint(double x) { return __builtin_llrint(x); }
static __attribute__((noinline)) long long d_llround(double x) { return __builtin_llround(x); }
static __attribute__((noinline)) long long d_lrint(double x) { return __builtin_lrint(x); }
static __attribute__((noinline)) long long d_lround(double x) { return __builtin_lround(x); }
static __attribute__((noinline)) long long f_llrint(float x) { return __builtin_llrintf(x); }
static __attribute__((noinline)) long long f_llround(float x) { return __builtin_llroundf(x); }
static __attribute__((noinline)) long long f_lrint(float x) { return __builtin_lrintf(x); }
static __attribute__((noinline)) long long f_lround(float x) { return __builtin_lroundf(x); }

// Each of the ten kinds of number that a number is one of, and some of them together
static __attribute__((noinline)) long long d_classes(double x)
{
    long long result = 0;
    result |= __builtin_isfpclass(x, 1) << 0 | __builtin_isfpclass(x, 2) << 1 | __builtin_isfpclass(x, 4) << 2 | __builtin_isfpclass(x, 8) << 3;
    result |= __builtin_isfpclass(x, 16) << 4 | __builtin_isfpclass(x, 32) << 5 | __builtin_isfpclass(x, 64) << 6 | __builtin_isfpclass(x, 128) << 7;
    result |= __builtin_isfpclass(x, 256) << 8 | __builtin_isfpclass(x, 512) << 9 | __builtin_isfpclass(x, 0x3f) << 10 | __builtin_isfpclass(x, 0x1b0) << 11;
    result |= __builtin_isnan(x) << 12 | (__builtin_isinf(x) != 0) << 13 | __builtin_isfinite(x) << 14 | __builtin_isnormal(x) << 15;
    return result + 100000 * __builtin_fpclassify(1, 2, 3, 4, 5, x);
}

static __attribute__((noinline)) long long f_classes(float x)
{
    long long result = 0;
    result |= __builtin_isfpclass(x, 1) << 0 | __builtin_isfpclass(x, 2) << 1 | __builtin_isfpclass(x, 4) << 2 | __builtin_isfpclass(x, 8) << 3;
    result |= __builtin_isfpclass(x, 16) << 4 | __builtin_isfpclass(x, 32) << 5 | __builtin_isfpclass(x, 64) << 6 | __builtin_isfpclass(x, 128) << 7;
    result |= __builtin_isfpclass(x, 256) << 8 | __builtin_isfpclass(x, 512) << 9 | __builtin_isfpclass(x, 0x3f) << 10 | __builtin_isfpclass(x, 0x1b0) << 11;
    result |= __builtin_isnan(x) << 12 | (__builtin_isinf(x) != 0) << 13 | __builtin_isfinite(x) << 14 | __builtin_isnormal(x) << 15;
    return result + 100000 * __builtin_fpclassify(1, 2, 3, 4, 5, x);
}

// Between an integer of 128 bits and a float or a double
static __attribute__((noinline)) double d_from_wide(__int128 w) { return (double)w; }
static __attribute__((noinline)) double d_from_unsigned_wide(unsigned __int128 w) { return (double)w; }
static __attribute__((noinline)) float f_from_wide(__int128 w) { return (float)w; }
static __attribute__((noinline)) float f_from_unsigned_wide(unsigned __int128 w) { return (float)w; }
static __attribute__((noinline)) __int128 d_to_wide(double d) { return (__int128)d; }
static __attribute__((noinline)) unsigned __int128 d_to_unsigned_wide(double d) { return (unsigned __int128)d; }
static __attribute__((noinline)) __int128 f_to_wide(float f) { return (__int128)f; }

void run(void)
{
    double zero = 0;
    double infinity = 1 / zero;
    double nan = zero / zero;
    static const double values[] =
    {
        0.0, -0.0, 0.5, -0.5, 1.0, -1.0, 1.5, -1.5, 2.5, -2.5, 3.5, 0.49999999999999994, -0.49999999999999994, 2.0, 10.0, 0.1, -0.7,
        123456.789, -98765.4321, 4503599627370496.5, -4503599627370497.0, 1e-300, 4.9e-324, 2.2250738585072014e-308, 1e15, 0.75, 7.0,
    };
    const int count = sizeof(values) / sizeof(values[0]);

    for (int i = 0; i < count; i++)
    {
        double x = values[i];
        float y = (float)x;
        emit(bits(d_sqrt(x)));
        emit(bits(d_fabs(x)));
        emit(bits(d_floor(x)));
        emit(bits(d_ceil(x)));
        emit(bits(d_trunc(x)));
        emit(bits(d_round(x)));
        emit(bits(d_rint(x)));
        emit(bits(d_nearbyint(x)));
        emit(bits(d_roundeven(x)));
        emit(bitsf(f_sqrt(y)));
        emit(bitsf(f_fabs(y)));
        emit(bitsf(f_floor(y)));
        emit(bitsf(f_ceil(y)));
        emit(bitsf(f_trunc(y)));
        emit(bitsf(f_round(y)));
        emit(bitsf(f_rint(y)));
        emit(bitsf(f_nearbyint(y)));
        emit(bitsf(f_roundeven(y)));
        emit(d_classes(x));
        emit(f_classes(y));
        if (x > -1e15 && x < 1e15)
        {
            emit(d_llrint(x));
            emit(d_llround(x));
            emit(f_llrint(y));
            emit(f_llround(y));
        }

        if (x > -1e9 && x < 1e9)
        {
            emit(d_lrint(x));
            emit(d_lround(x));
            emit(f_lrint(y));
            emit(f_lround(y));
        }

        for (int j = 0; j < count; j += 2)
        {
            double z = values[j];
            emit(bits(d_copysign(x, z)));
            emit(bitsf(f_copysign(y, (float)z)));
            emit(bits(d_fmod(x, z)));
            emit(bitsf(f_fmod(y, (float)z)));
            emit(bits(d_fma(x, z, values[(i + j) % count])));
            emit(bitsf(f_fma(y, (float)z, (float)values[(i + j) % count])));

            // The lesser of the two zeros is whichever a library says
            if (x != z)
            {
                emit(bits(d_fmin(x, z)));
                emit(bits(d_fmax(x, z)));
            }

            if (y != (float)z)
            {
                emit(bitsf(f_fmin(y, (float)z)));
                emit(bitsf(f_fmax(y, (float)z)));
            }
        }

        for (int n = -5; n <= 9; n += 2)
        {
            emit(bits(d_powi(x, n)));
            emit(bitsf(f_powi(y, n)));
            emit(bits(d_ldexp(x, n * 7)));
            emit(bitsf(f_ldexp(y, n * 7)));
        }

        emit(bits(d_ldexp(x, 2000)));
        emit(bits(d_ldexp(x, -1060)));
        emit(bitsf(f_ldexp(y, -140)));
    }

    emit(d_classes(nan));
    emit(d_classes(infinity));
    emit(d_classes(-infinity));
    emit(f_classes((float)nan));
    emit(f_classes((float)infinity));
    emit(f_classes(1e-40f));
    emit(f_classes(-1e-40f));
    emit(bits(d_sqrt(-1.0)));
    emit(bits(d_sqrt(infinity)));
    emit(bits(d_floor(infinity)));
    emit(bits(d_round(nan)));
    emit(bits(d_fmin(nan, 1.0)));
    emit(bits(d_fmax(1.0, nan)));
    emit(bitsf(f_fmin((float)nan, 1.0f)));
    emit(bits(d_fma(0x1.0000000000001p0, 0x1.0000000000001p0, -0x1.0000000000002p0)));    // what a product rounded first loses
    emit(bits(d_fma(infinity, 1.0, -infinity)));
    emit(bits(d_fma(1e308, 10.0, -infinity)));
    emit(bitsf(f_fma(0x1.000002p0f, 0x1.000002p0f, -0x1.000004p0f)));
    emit(bits(d_fmod(5.5, infinity)));
    emit(bits(d_fmod(infinity, 5.5)));
    emit(bits(d_fmod(1e300, 3.0)));
    emit(bits(d_powi(2.0, 1000)));
    emit(bits(d_powi(2.0, -1074)));
    emit(bits(d_powi(nan, 0)));
    emit(bits(d_ldexp(infinity, -5)));
    emit(bits(d_ldexp(1.0, -1074)));
    emit(bits(d_ldexp(1.0, -1075)));
    emit(bits(d_ldexp(1.5, -1074)));
    emit(bits(d_ldexp(0x1.fffffffffffffp0, 1023)));
    emit(bits(d_ldexp(0x1.fffffffffffffp0, 1024)));

    static const double arguments[] = { 0.0, 0.5, 1.0, -1.0, 2.0, 3.141592653589793, -7.25, 100.0, 1e-5, 0.999 };
    for (unsigned i = 0; i < sizeof(arguments) / sizeof(arguments[0]); i++)
    {
        double x = arguments[i];
        float y = (float)x;
        emit(near(d_sin(x)));
        emit(near(d_cos(x)));
        emit(near(d_exp(x / 8)));
        emit(near(d_exp2(x / 8)));
        emit(near(d_log(x)));
        emit(near(d_log2(x)));
        emit(near(d_log10(x)));
        emit(nearf(f_sin(y)));
        emit(nearf(f_cos(y)));
        emit(nearf(f_exp(y / 8)));
        emit(nearf(f_exp2(y / 8)));
        emit(nearf(f_log(y)));
        emit(nearf(f_log2(y)));
        emit(nearf(f_log10(y)));
        for (unsigned j = 0; j < 5; j++)
        {
            emit(near(d_pow(x, arguments[j])));
            emit(nearf(f_pow(y, (float)arguments[j])));
        }
    }

    emit(near(d_exp(800)));
    emit(near(d_exp(-800)));
    emit(near(d_log(zero)));
    emit(near(d_log(-1)));
    emit(near(d_pow(2, 0.5)));
    emit(near(d_pow(-8, 1.0 / 3)));
    emit(near(d_pow(zero, zero)));
    emit(near(d_sin(infinity)));

    // Wider than CIL converts
    static const __int128 wide[] =
    {
        0, 1, -1, 1000000007, ((__int128)1 << 100) + 12345, -(((__int128)1 << 100) + 12345), ((__int128)1 << 126) + ((__int128)1 << 73),
        ((__int128)1 << 126) + ((__int128)3 << 72), ((__int128)1 << 64) + ((__int128)1 << 40) + 1, -(((__int128)1 << 64) + ((__int128)1 << 39)),
        ((__int128)0x1000001 << 40) + 1,
    };
    for (unsigned i = 0; i < sizeof(wide) / sizeof(wide[0]); i++)
    {
        emit(bits(d_from_wide(wide[i])));
        emit(bitsf(f_from_wide(wide[i])));
        emit(bits(d_from_unsigned_wide((unsigned __int128)wide[i])));
        emit(bitsf(f_from_unsigned_wide((unsigned __int128)wide[i])));
    }

    static const double to_wide[] = { 0.0, -0.99, 1.5, -1e30, 1e38, 1.7e38, -1.7e38, 123456789012345678901234567890.0, 0x1p126 };
    for (unsigned i = 0; i < sizeof(to_wide) / sizeof(to_wide[0]); i++)
    {
        __int128 w = d_to_wide(to_wide[i]);
        emit((long long)(w >> 64));
        emit((long long)w);
        w = f_to_wide((float)to_wide[i]);
        emit((long long)(w >> 64));
        emit((long long)w);
        if (to_wide[i] >= 0)
        {
            unsigned __int128 u = d_to_unsigned_wide(to_wide[i] * 2);
            emit((long long)(u >> 64));
            emit((long long)u);
        }
    }
}
