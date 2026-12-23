// Integer arithmetic of every width, signed and unsigned, on values of a generator.
extern void emit(long long value);

static unsigned long long state = 0x9E3779B97F4A7C15ULL;

static unsigned long long next(void)
{
    state ^= state << 13;
    state ^= state >> 7;
    state ^= state << 17;
    return state;
}

#define CHECK(type, name)                                                          \
    static __attribute__((noinline)) long long name(type a, type b, int shift)          \
    {                                                                              \
        long long sum = 0;                                                              \
        sum += (long long)(type)(a + b);                                                \
        sum += (long long)(type)(a - b) * 3;                                            \
        sum += (long long)(type)(a * b) * 5;                                            \
        if (b != 0 && !(b == (type)-1 && a == (type)((type)1 << (sizeof(type) * 8 - 1)))) { \
            sum += (long long)(type)(a / b) * 7;                                        \
            sum += (long long)(type)(a % b) * 11;                                       \
        }                                                                          \
        sum += (long long)(type)(a & b) * 13;                                           \
        sum += (long long)(type)(a | b) * 17;                                           \
        sum += (long long)(type)(a ^ b) * 19;                                           \
        sum += (long long)(type)(a >> shift) * 23;                                      \
        sum += (long long)(type)((type)((unsigned long long)a << shift)) * 29;               \
        sum += (a < b) + 2 * (a <= b) + 4 * (a > b) + 8 * (a >= b) + 16 * (a == b) + 32 * (a != b); \
        sum += (long long)(type)(-a) * 31;                                              \
        sum += (long long)(type)(~a) * 37;                                              \
        return sum;                                                                \
    }

CHECK(signed char, check_s8)
CHECK(unsigned char, check_u8)
CHECK(short, check_s16)
CHECK(unsigned short, check_u16)
CHECK(int, check_s32)
CHECK(unsigned int, check_u32)
CHECK(long long, check_s64)
CHECK(unsigned long long, check_u64)

static __attribute__((noinline)) long long conversions(long long v)
{
    long long sum = 0;
    sum += (signed char)v;
    sum += (unsigned char)v * 3LL;
    sum += (short)v * 5LL;
    sum += (unsigned short)v * 7LL;
    sum += (int)v * 11LL;
    sum += (unsigned int)v * 13LL;
    sum += (long long)(int)(signed char)(v >> 8);
    sum += (unsigned long long)(unsigned int)(v >> 16) >> 3;
    sum += (_Bool)(v & 0x100);
    return sum;
}

void run(void)
{
    for (int i = 0; i < 200; i++) {
        unsigned long long a = next(), b = next();
        if (i % 7 == 0) b = 0;
        if (i % 11 == 0) b = (unsigned long long)-1;
        if (i % 13 == 0) a = 1ULL << 63, b = (unsigned long long)-1;
        if (i % 17 == 0) a &= 0xFF, b &= 0xF;
        long long sum = 0;
        sum += check_s8((signed char)a, (signed char)b, i % 8);
        sum += check_u8((unsigned char)a, (unsigned char)b, i % 8);
        sum += check_s16((short)a, (short)b, i % 16);
        sum += check_u16((unsigned short)a, (unsigned short)b, i % 16);
        sum += check_s32((int)a, (int)b, i % 32);
        sum += check_u32((unsigned int)a, (unsigned int)b, i % 32);
        sum += check_s64((long long)a, (long long)b, i % 64);
        sum += check_u64(a, b, i % 64);
        sum += conversions((long long)a);
        emit(sum);
    }
}
