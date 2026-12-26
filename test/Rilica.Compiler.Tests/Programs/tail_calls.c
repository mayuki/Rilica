// Calls that must be tail calls (`musttail`): the caller's frame is given up before the callee runs, so that a chain
// of any length runs in the stack of one call. Each chain here is longer than the stack has room for.
extern void emit(long long value);

#define NOINLINE __attribute__((noinline))
#define TAIL __attribute__((musttail)) return
#define FAR 1000000

// Two functions that call each other
static NOINLINE int is_odd(unsigned n);
static NOINLINE int is_even(unsigned n)
{
    if (n == 0) return 1;
    TAIL is_odd(n - 1);
}

static NOINLINE int is_odd(unsigned n)
{
    if (n == 0) return 0;
    TAIL is_even(n - 1);
}

// The instructions of a machine, each a function that calls the next one through a table
typedef struct { const unsigned char *code; long long memory[4]; long long steps; } machine;
typedef long long (*instruction)(machine *m, const unsigned char *pc, long long acc, long long count);
static const instruction table[];
#define NEXT m->steps++; TAIL table[*pc](m, pc, acc, count)

static NOINLINE long long add(machine *m, const unsigned char *pc, long long acc, long long count)
{
    acc += m->memory[pc[1]] + count;
    pc += 2;
    NEXT;
}

static NOINLINE long long store(machine *m, const unsigned char *pc, long long acc, long long count)
{
    m->memory[pc[1]] = acc ^ (acc >> 7);
    pc += 2;
    NEXT;
}

static NOINLINE long long loop(machine *m, const unsigned char *pc, long long acc, long long count)
{
    if (--count) {
        pc = m->code;
    } else {
        pc += 1;
    }

    NEXT;
}

static NOINLINE long long halt(machine *m, const unsigned char *pc, long long acc, long long count)
{
    return acc * 31 + m->steps;
}

static const instruction table[] = { add, store, loop, halt };

// More arguments than there are registers for them, that change places
static NOINLINE double turn(int n, long long a, long long b, long long c, long long d, long long e, long long f, long long g, long long h, double x, double y, float z)
{
    if (n == 0) return (double)(a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7 * g + 8 * h) + x * 2 + y * 3 + z;
    TAIL turn(n - 1, b, c, d, e, f, g, h, a + 1, y, x + 1, z);
}

// Variables on the stack, which is given back before the call and not after it. Their addresses go to another
// function, which the compiler cannot look into
static void (*volatile change)(long long *values, int count);
static void change_values(long long *values, int count)
{
    for (int i = 0; i < count; i++) {
        values[i] = values[i] * 5 + i;
    }
}

static NOINLINE long long with_variables(int n, long long sum)
{
    long long values[64];
    if (n == 0) return sum;
    values[0] = sum & 0xFFFF;
    values[n & 63] = n;
    change(values, 1);
    change(values + (n & 63), 1);
    TAIL with_variables(n - 1, sum + values[0] + values[n & 63]);
}

// A variable aligned beyond what a frame is
static NOINLINE long long with_aligned(int n, long long sum)
{
    _Alignas(64) long long values[8];
    if (n == 0) return sum;
    values[0] = n;
    change(values, 1);
    TAIL with_aligned(n - 1, sum + values[0] + ((unsigned long long)values & 63));
}

// Results that are not one number
struct pair { long long a, b; };
struct five { long long v[5]; };

static NOINLINE struct pair pair_of(int n, long long a, long long b)
{
    if (n == 0) {
        struct pair result = { a, b };
        return result;
    }

    TAIL pair_of(n - 1, b + n, a ^ n);
}

static NOINLINE struct five five_of(int n, long long value)
{
    if (n == 0) {
        struct five result = { { value, value + 1, value * 2, -value, value ^ 5 } };
        return result;
    }

    TAIL five_of(n - 1, value * 3 + n);
}

// Nothing is returned
static long long seen;
static NOINLINE void count_down(int n, signed char step)
{
    seen += step;
    if (n == 0) return;
    TAIL count_down(n - 1, (signed char)(step * 3));
}

// Narrow results
static NOINLINE signed char narrow(int n, signed char value)
{
    if (n == 0) return value;
    TAIL narrow(n - 1, (signed char)(value * 7 + n));
}

// One that the program could as well inline, and that calls in other ways besides
static long long small(long long value, int n)
{
    if (n <= 0) return value;
    long long inner = small(value + 1, n - 100000);
    TAIL small(inner, n - 100001);
}

void run(void)
{
    static const unsigned char code[] = { 0, 1, 1, 2, 0, 2, 1, 1, 2, 3 };
    machine m = { .code = code, .memory = { 1, 2, 3, 4 } };
    change = change_values;
    emit(is_even(FAR));
    emit(is_odd(FAR));
    emit(is_even(FAR + 1));
    emit(table[code[0]](&m, code, 7, FAR));
    emit(m.memory[1]);
    emit(m.memory[2]);
    emit((long long)turn(FAR, 1, 2, 3, 4, 5, 6, 7, 8, 0.5, 1.5, 2.25f));
    emit(with_variables(FAR, 3));
    emit(with_aligned(FAR, 3));
    struct pair p = pair_of(FAR, 1, 2);
    emit(p.a);
    emit(p.b);
    struct five f = five_of(FAR, 3);
    for (int i = 0; i < 5; i++) emit(f.v[i]);
    count_down(FAR, 5);
    emit(seen);
    emit(narrow(FAR, 3));
    emit(small(1, 400000));
}
