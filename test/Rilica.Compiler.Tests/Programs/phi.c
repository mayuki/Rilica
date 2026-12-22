// Values that loops carry and exchange: every edge assigns several of them at once.
extern void emit(long value);

static __attribute__((noinline)) long fibonacci(int n)
{
    long a = 0, b = 1;
    while (n-- > 0) {
        long t = a + b;
        a = b;
        b = t;
    }
    return a;
}

static __attribute__((noinline)) long gcd(long a, long b)
{
    while (b != 0) {
        long t = a % b;
        a = b;
        b = t;
    }
    return a;
}

static __attribute__((noinline)) long rotate3(long a, long b, long c, int n)
{
    for (int i = 0; i < n; i++) {
        long t = a;
        a = b;
        b = c;
        c = t;
        if (i & 1) { t = a; a = c; c = t; }
    }
    return a * 10000 + b * 100 + c;
}

static __attribute__((noinline)) long swap_in_loop(long x, long y, int n)
{
    long s = 0;
    for (int i = 0; i < n; i++) {
        s += x - y;
        long t = x; x = y; y = t;
        if (s > 100) { x += 1; } else { y -= 1; }
    }
    return s * 1000 + x * 10 + y;
}

static __attribute__((noinline)) long nested(int n)
{
    long total = 0, carry = 1;
    for (int i = 0; i < n; i++) {
        long inner = carry;
        for (int j = 0; j < i; j++) {
            long t = inner;
            inner = carry + j;
            carry = t;
        }
        total += inner ^ carry;
    }
    return total;
}

void run(void)
{
    for (int i = 0; i < 30; i += 3) emit(fibonacci(i));
    emit(gcd(1071, 462));
    emit(gcd(1L << 40, 3L << 20));
    for (int i = 0; i < 8; i++) emit(rotate3(1, 2, 3, i));
    for (int i = 0; i < 12; i++) emit(swap_in_loop(50 + i, 7, i));
    for (int i = 0; i < 15; i++) emit(nested(i));
}
