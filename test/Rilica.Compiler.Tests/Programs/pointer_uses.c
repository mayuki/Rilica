typedef __UINTPTR_TYPE__ uintptr_t;

// Repeated casts and indexed loads give each branch a different last use of the same pointer.
extern void emit(long long value);
static unsigned data[32];

static __attribute__((noinline)) unsigned sum(unsigned *base, unsigned n)
{
    unsigned total = 0;
    for (unsigned i = 0; i < n; i++) {
        unsigned *p = base + (i & 15);
        unsigned *q = p + 3;
        uintptr_t a = (uintptr_t)p;
        uintptr_t b = (uintptr_t)q;
        if (*p & 1)
            total += *q + (unsigned)(b - a);
        else
            total ^= p[2] + (unsigned)((uintptr_t)(q + 1) - a);
        q[1] += total;
        if (total & 8)
            p[1] ^= q[1] + *p;
    }
    return total;
}

void run(void)
{
    for (unsigned i = 0; i < 32; i++) data[i] = i * 37 + 9;
    for (unsigned n = 0; n < 64; n++) emit(sum(data, n));
}
