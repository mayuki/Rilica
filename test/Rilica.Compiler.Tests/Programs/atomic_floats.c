// Atomic operations on floating point: a sum, a difference, the greater, the lesser and an exchange.
extern void emit(long long value);

#define SEQ __ATOMIC_SEQ_CST

static long long bits_of_double(double value) { long long to; __builtin_memcpy(&to, &value, sizeof to); return to; }
static long long bits_of_float(float value) { int to; __builtin_memcpy(&to, &value, sizeof to); return to; }

#define CHECK(type)                                                            \
    static __attribute__((noinline)) void check_##type(type *cell, type a, type b)  \
    {                                                                          \
        __atomic_store(cell, &a, SEQ);                                         \
        emit(bits_of_##type(__atomic_fetch_add(cell, b, SEQ)));                \
        emit(bits_of_##type(__atomic_fetch_sub(cell, a, __ATOMIC_RELAXED)));   \
        emit(bits_of_##type(__atomic_add_fetch(cell, a, SEQ)));                \
        emit(bits_of_##type(__atomic_fetch_max(cell, b, SEQ)));                \
        emit(bits_of_##type(__atomic_fetch_min(cell, a, SEQ)));                \
        type old;                                                              \
        __atomic_exchange(cell, &b, &old, SEQ);                                \
        emit(bits_of_##type(old));                                             \
        /* One whose old value nobody reads */                                 \
        __atomic_fetch_add(cell, (type)0.1, SEQ);                              \
        __atomic_load(cell, &old, SEQ);                                        \
        emit(bits_of_##type(old));                                             \
    }

CHECK(double)
CHECK(float)

static struct { int before; float f; double d; int after; } cells = { 11, 0, 0, 22 };

void run(void)
{
    static const double numbers[] = { 0.1, -1.0 / 3, 3e10, -2.5e-3, 1e-30, 123456.789, -7, 1e30 };
    int count = sizeof numbers / sizeof *numbers;
    for (int i = 0; i < count; i++) {
        for (int k = 0; k < count; k++) {
            check_double(&cells.d, numbers[i], numbers[k]);
            check_float(&cells.f, (float)numbers[i], (float)numbers[k]);
        }
    }

    // Infinities, and a difference of them that is no number (whose bits are the processor's own)
    double infinite = __builtin_inf();
    check_double(&cells.d, infinite, 1);
    check_float(&cells.f, 1, -(float)infinite);
    __atomic_store(&cells.d, &infinite, SEQ);
    __atomic_fetch_sub(&cells.d, infinite, SEQ);
    emit(__builtin_isnan(cells.d));
    __atomic_fetch_add(&cells.d, 1.0, SEQ);
    emit(__builtin_isnan(cells.d));
    __atomic_fetch_max(&cells.d, 5.0, SEQ);
    emit(bits_of_double(cells.d));

    // Nothing next to the cells was written
    emit(cells.before * 100 + cells.after);
}
