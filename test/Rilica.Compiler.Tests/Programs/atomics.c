// Atomic operations of every width, as the builtins of C give them.
extern void emit(long long value);

#define SEQ __ATOMIC_SEQ_CST

#define CHECK(type, name)                                                               \
    static __attribute__((noinline)) long long name(type *cell, type a, type b)              \
    {                                                                                   \
        long long sum = 0;                                                                   \
        __atomic_store_n(cell, a, SEQ);                                                 \
        sum += (long long)__atomic_fetch_add(cell, b, SEQ);                                  \
        sum += 3 * (long long)__atomic_fetch_sub(cell, (type)(b + 1), SEQ);                  \
        sum += 5 * (long long)__atomic_fetch_and(cell, (type)(a | 0x0F), SEQ);               \
        sum += 7 * (long long)__atomic_fetch_or(cell, (type)(b & 0x33), SEQ);                \
        sum += 11 * (long long)__atomic_fetch_xor(cell, (type)0x55, SEQ);                    \
        sum += 13 * (long long)__atomic_fetch_nand(cell, a, SEQ);                            \
        sum += 17 * (long long)__atomic_exchange_n(cell, b, SEQ);                            \
        sum += 19 * (long long)__atomic_add_fetch(cell, a, SEQ);                             \
        type expected = (type)(a + b);                                                  \
        sum += 23 * __atomic_compare_exchange_n(cell, &expected, (type)7, 0, SEQ, SEQ); \
        sum += 29 * (long long)expected;                                                     \
        expected = (type)99;                                                            \
        sum += 31 * __atomic_compare_exchange_n(cell, &expected, (type)8, 0, SEQ, SEQ); \
        sum += 37 * (long long)expected;                                                     \
        sum += 41 * (long long)__atomic_load_n(cell, SEQ);                                   \
        return sum;                                                                     \
    }

CHECK(signed char, check_s8)
CHECK(unsigned char, check_u8)
CHECK(short, check_s16)
CHECK(unsigned short, check_u16)
CHECK(int, check_s32)
CHECK(unsigned int, check_u32)
CHECK(long long, check_s64)
CHECK(unsigned long long, check_u64)

static struct { char before; signed char s8; unsigned char u8; short s16; unsigned short u16; int s32; unsigned u32; long long s64; unsigned long long u64; char after; } cells;

void run(void)
{
    unsigned long long v = 0x243F6A8885A308D3ULL;
    cells.before = 11;
    cells.after = 22;
    for (int i = 0; i < 40; i++) {
        unsigned long long a = v, b = v >> 17 | v << 47;
        long long sum = 0;
        sum += check_s8(&cells.s8, (signed char)a, (signed char)b);
        sum += check_u8(&cells.u8, (unsigned char)a, (unsigned char)b);
        sum += check_s16(&cells.s16, (short)a, (short)b);
        sum += check_u16(&cells.u16, (unsigned short)a, (unsigned short)b);
        sum += check_s32(&cells.s32, (int)a, (int)b);
        sum += check_u32(&cells.u32, (unsigned)a, (unsigned)b);
        sum += check_s64(&cells.s64, (long long)a, (long long)b);
        sum += check_u64(&cells.u64, a, b);
        emit(sum);
        v = v * 6364136223846793005ULL + 1442695040888963407ULL;
    }
    // Nothing next to the cells was written
    emit(cells.before * 100 + cells.after);
    __atomic_thread_fence(SEQ);
    emit(cells.s8 + cells.u8 + cells.s16 + cells.u16 + (long long)cells.s32 + cells.u32 + cells.s64 + (long long)cells.u64);
}
