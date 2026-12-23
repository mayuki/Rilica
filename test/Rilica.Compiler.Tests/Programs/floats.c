// Floating point: arithmetic, comparisons with what is not a number, conversions.
extern void emit(long long value);

static __attribute__((noinline)) long long compare(double a, double b)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b)
        + 64 * !(a < b) + 128 * !(a >= b) + 256 * (a != a) + 512 * !(a == b);
}

static __attribute__((noinline)) long long comparef(float a, float b)
{
    return (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b);
}

static __attribute__((noinline)) double horner(const double *coefficients, int count, double x)
{
    double value = 0;
    for (int i = count - 1; i >= 0; i--) value = value * x + coefficients[i];
    return value;
}

static __attribute__((noinline)) long long convert(double d, float f, long long l, unsigned long long u, int i, unsigned n)
{
    long long sum = 0;
    sum += (long long)d + 3 * (int)d + 5 * (long long)f;
    sum += (long long)((double)l / 3) + (long long)((float)i * 2) + (long long)((double)u / 7) + (long long)((double)n * 5);
    sum += (long long)(unsigned)(d < 0 ? -d : d) + (long long)(unsigned long long)(f < 0 ? -f : f);
    sum += (long long)((float)d * 100) + (long long)((double)f * 100);
    return sum;
}

static __attribute__((noinline)) long long bits_of(double d, float f)
{
    union { double d; long long l; } a = { d };
    union { float f; int i; } b = { f };
    return a.l ^ b.i;
}

// In memory from the start: the zero that is negative is not the zero that a memory is full of
static double g_negative_zero = -0.0;
static float g_negative_zero_float = -0.0f;
static volatile double g_zero = 0.0;

void run(void)
{
    emit(bits_of(g_negative_zero, g_negative_zero_float));
    emit(bits_of(g_zero, 1.0f));
    g_negative_zero += g_zero;
    g_negative_zero_float *= 2;
    emit(bits_of(g_negative_zero, g_negative_zero_float));

    double nan = 0.0;
    nan = nan / nan;
    static const double values[] = { 0.0, -0.0, 1.5, -1.5, 1e300, -1e300, 4.9e-324, 123456.789 };
    for (unsigned i = 0; i < 8; i++)
        for (unsigned j = 0; j < 8; j++) emit(compare(values[i], values[j]) + 1000 * comparef((float)values[i], (float)values[j]));
    emit(compare(nan, 1.0));
    emit(compare(1.0, nan));
    emit(compare(nan, nan));
    emit(comparef((float)nan, 1.0f));

    static const double coefficients[] = { 1.0, -2.5, 0.125, 3.0, -0.0625 };
    for (int i = -4; i <= 4; i++) emit((long long)(horner(coefficients, 5, i * 0.75) * 1024));

    emit(convert(1234.75, -99.5f, -1000000000007LL, 1ULL << 63, -17, 4000000000u));
    emit(convert(-0.99, 0.99f, 7, 7, 7, 7));
    emit(bits_of(1.0, 1.0f));
    emit(bits_of(-2.5, 0.1f));

    float accumulated = 0;
    for (int i = 1; i <= 100; i++) accumulated += 1.0f / (float)i;
    emit((long long)(accumulated * 1000000));
    double product = 1;
    for (int i = 1; i <= 20; i++) product *= i;
    emit((long long)product);
    emit((long long)(product / 3.0 - (double)(long long)(product / 3.0) > 0.5));
    emit((long long)(7.5 - (double)(long long)(7.5 / 2.0) * 2.0));
}
