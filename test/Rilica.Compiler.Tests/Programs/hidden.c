// Templates of assembly without an instruction, by which C code hides values from its compiler: each output has the
// value of the input that is tied to it, wherever that is among the operands.
extern void emit(long long value);
#define NOINLINE __attribute__((noinline))

struct big { long long a, b, c; };

static int calls;
static NOINLINE long long next(void) { return ++calls; }

NOINLINE long long two(long long x, long long y)
{
    __asm__("" : "+r"(x), "+r"(y));
    return x * 1000 + y;
}

NOINLINE long long of_three_sizes(long long x, int y, short z)
{
    __asm__("" : "+r"(x), "+r"(y), "+r"(z));
    return x * 1000003 + y * 1009 + z;
}

NOINLINE long long exchanged(long long x, long long y)
{
    long long a, b;
    __asm__("" : "=r"(a), "=r"(b) : "1"(x), "0"(y));
    return a * 1000 + b;
}

NOINLINE long long one_of_two(long long x, long long y)
{
    __asm__("" : "+r"(x), "+r"(y));
    return y;
}

// An input that no output is tied to, behind the one that is and before it
NOINLINE long long with_an_input_behind(long long x, long long y)
{
    __asm__("" : "=r"(x) : "0"(x), "r"(y));
    return x;
}

NOINLINE long long with_an_input_before(long long x, long long y)
{
    __asm__("" : "+r"(x) : "r"(y));
    return x;
}

NOINLINE long long with_a_call(long long x)
{
    __asm__("" : "+r"(x) : "r"(next()));
    return x;
}

// Outputs in memory: one that is read there, and one whose value is an input
NOINLINE long long beside_memory(long long x, long long y)
{
    __asm__("" : "+r"(x), "+m"(y));
    return x * 1000 + y;
}

NOINLINE long long several_beside_memory(long long x, long long y, struct big z)
{
    z.b += x;
    __asm__ volatile("" : "+r"(x), "+r"(y), "+m"(z) : : "memory");
    return x * 1000000 + y * 1000 + z.b;
}

NOINLINE void anywhere(long long *x, long long *y)
{
    long long a = *x + 1, b = *y + 1;
    __asm__("" : "=rm"(*x), "=rm"(*y) : "0"(a), "1"(b));
}

NOINLINE long long anywhere_and_a_result(volatile long long *x, long long y)
{
    __asm__("" : "+g"(*x), "+r"(y));
    return y * 1000 + *x;
}

// What each round hides is what the next one begins with
NOINLINE long long rounds(const long long *items, int count)
{
    long long sum = 0, last = 0;
    for (int i = 0; i < count; i++) {
        sum += items[i] * 3;
        last = items[i] - last;
        __asm__ volatile("" : "+r"(sum), "+r"(last) : : "memory");
    }
    return sum * 1000 + last;
}

void run(void)
{
    volatile int seven = 7;
    int n = seven;

    emit(two(n, n + 1));
    emit(two(-n, 1LL << 40));
    emit(of_three_sizes(1LL << 33, -n, (short)(n * 1000)));
    emit(exchanged(n, n + 1));
    emit(one_of_two(n, n + 1));
    emit(with_an_input_behind(n, n + 1));
    emit(with_an_input_before(n, n + 1));
    emit(with_a_call(n));
    emit(calls);
    emit(beside_memory(n, n + 1));
    emit(several_beside_memory(n, n + 1, (struct big){ 1, 2, 3 }));

    long long x = n, y = n * 10;
    anywhere(&x, &y);
    emit(x * 1000 + y);
    volatile long long z = n;
    emit(anywhere_and_a_result(&z, 5));

    long long items[] = { n, -3, 1LL << 35, 12, 5 };
    emit(rounds(items, 5));
}
