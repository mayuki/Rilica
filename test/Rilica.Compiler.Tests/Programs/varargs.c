// Arguments of a variable number, of every kind that a program can pass so.
extern void emit(long long value);

typedef __builtin_va_list va_list;
#define va_start(list, last) __builtin_va_start(list, last)
#define va_arg(list, type) __builtin_va_arg(list, type)
#define va_end(list) __builtin_va_end(list)
#define va_copy(to, from) __builtin_va_copy(to, from)
#define NOINLINE __attribute__((noinline))

struct small { int a; short b; };
struct twelve { int a, b, c; };
struct sixteen { long long a, b; };
struct big { long long a, b, c; };
struct f2 { float x, y; };
struct f3 { float x, y, z; };
struct d1 { double x; };
struct d3 { double x, y, z; };
struct d4 { double x, y, z, w; };
struct quad { long double x; };

static long long scale(double value) { return (long long)(value * 1000.0); }

// Takes what the letters of the format say, from a list that another function began
NOINLINE long long vtake(const char *format, va_list list)
{
    long long sum = 0;
    for (; *format; format++) {
        sum = sum * 31 % 1000003;
        switch (*format) {
        case 'c': sum += (char)va_arg(list, int); break;
        case 's': sum += (short)va_arg(list, int); break;
        case 'i': sum += va_arg(list, int); break;
        case 'u': sum += va_arg(list, unsigned); break;
        case 'l': sum += va_arg(list, long long); break;
        case 'f': sum += scale(va_arg(list, double)); break;
        case 'p': sum += *va_arg(list, int *); break;
        case 'q': sum += (long long)(va_arg(list, long double) * 8); break;
        case 'S': { struct small v = va_arg(list, struct small); sum += v.a + v.b * 3; break; }
        case 'T': { struct twelve v = va_arg(list, struct twelve); sum += v.a + v.b * 3 + v.c * 5; break; }
        case 'X': { struct sixteen v = va_arg(list, struct sixteen); sum += v.a + v.b * 3; break; }
        case 'B': { struct big v = va_arg(list, struct big); sum += v.a + v.b * 3 + v.c * 5; break; }
        case '2': { struct f2 v = va_arg(list, struct f2); sum += scale(v.x + v.y * 3); break; }
        case '3': { struct f3 v = va_arg(list, struct f3); sum += scale(v.x + v.y * 3 + v.z * 5); break; }
        case 'd': { struct d1 v = va_arg(list, struct d1); sum += scale(v.x); break; }
        case 'D': { struct d3 v = va_arg(list, struct d3); sum += scale(v.x + v.y * 3 + v.z * 5); break; }
        case '4': { struct d4 v = va_arg(list, struct d4); sum += scale(v.x + v.y * 3 + v.z * 5 + v.w * 7); break; }
        case 'Q': { struct quad v = va_arg(list, struct quad); sum += (long long)(v.x * 4); break; }
        }
    }
    return sum;
}

NOINLINE long long take(const char *format, ...)
{
    va_list list;
    va_start(list, format);
    long long sum = vtake(format, list);
    va_end(list);
    return sum;
}

// Every argument read twice, from the list and from its copy, which has gone half the way
NOINLINE long long twice(int count, ...)
{
    va_list list, copy;
    long long sum = 0;
    va_start(list, count);
    for (int i = 0; i < count / 2; i++) sum += va_arg(list, int);
    va_copy(copy, list);
    for (int i = count / 2; i < count; i++) sum = sum * 3 + va_arg(list, int);
    for (int i = count / 2; i < count; i++) sum = sum * 5 + va_arg(copy, int);
    va_end(copy);
    va_end(list);
    return sum;
}

// More named arguments than there are registers for, of both kinds, before the others
NOINLINE long long late(int a, int b, int c, int d, int e, int f, int g, int h, int i, double x0, double x1, double x2, double x3, double x4, double x5, double x6, double x7, double x8, ...)
{
    va_list list;
    va_start(list, x8);
    long long sum = a + b + c + d + e + f + g + h + i + scale(x0 + x1 + x2 + x3 + x4 + x5 + x6 + x7 + x8);
    sum = sum * 7 + va_arg(list, int);
    sum = sum * 7 + scale(va_arg(list, double));
    sum = sum * 7 + va_arg(list, long long);
    va_end(list);
    return sum;
}

NOINLINE struct d3 make(const char *format, ...)
{
    va_list list;
    va_start(list, format);
    struct d3 r = { va_arg(list, double), va_arg(list, int), va_arg(list, double) };
    va_end(list);
    return r;
}

NOINLINE struct sixteen pair_of(struct sixteen by, ...)
{
    va_list list;
    va_start(list, by);
    struct sixteen s = va_arg(list, struct sixteen);
    va_end(list);
    s.a *= by.a;
    s.b *= by.b;
    return s;
}

NOINLINE long long nothing(int a, ...) { return a; }

// Reads its arguments before it knows whether they were passed, as a C library's fcntl and syscall do
NOINLINE long long some_of_six(int count, ...)
{
    long long read[6], sum = 0;
    va_list list;
    va_start(list, count);
    for (int i = 0; i < 6; i++) read[i] = va_arg(list, long long);
    va_end(list);
    for (int i = 0; i < count; i++) sum = sum * 3 + read[i];
    return sum + count;
}

void run(void)
{
    volatile int seven = 7;
    int n = seven;

    emit(take("i", n));
    emit(take("iii", n, -n, 1 << 30));
    emit(take("csiu", (char)-n, (short)(-n * 1000), n, 4000000000u));
    emit(take("ilili", n, 1LL << 40, -n, -(1LL << 40), 3));
    emit(take("fif", n * 0.5, n, (double)(n * 0.25f)));
    emit(take("ipil", n, &n, 5, 6LL));
    emit(take("iqiqq", n, (long double)n, 5, n * 0.5L, 3.25L));

    struct small s = { n, -3 };
    struct twelve t = { n, 2, -5 };
    struct sixteen x = { n, 1LL << 33 };
    struct big b = { n, -4, 1LL << 34 };
    struct f2 f2 = { n * 0.5f, 1.25f };
    struct f3 f3 = { n * 0.5f, 1.25f, -2.5f };
    struct d1 d1 = { n * 0.125 };
    struct d3 d3 = { n * 0.125, 2.5, -1.5 };
    struct d4 d4 = { n * 0.125, 2.5, -1.5, 8.25 };
    struct quad q = { n * 1.5L };
    emit(take("iSi", n, s, 3));
    emit(take("TiX", t, n, x));
    emit(take("iBi", n, b, 9));
    b.a = 100;
    emit(take("BB", b, b));
    emit(take("2i3i", f2, n, f3, 4));
    emit(take("dDi4i", d1, d3, n, d4, 5));
    emit(take("iQiQ", n, q, 5, q));
    emit(take("SiTfX2Bl3q4", s, n, t, 2.5, x, f2, b, 77LL, f3, 2.25L, d4));

    emit(twice(1, n));
    emit(twice(7, n, 1, -2, 3, -4, 5, -6));
    emit(late(1, 2, 3, 4, 5, 6, 7, 8, 9, 1, 2, 3, 4, 5, 6, 7, 8, 9.5, n, n * 0.5, -(1LL << 35)));

    struct d3 made = make("", 1.5, n, 2.5);
    emit(scale(made.x + made.y * 10 + made.z * 100));
    x = pair_of(x, x);
    emit(x.a);
    emit(x.b);
    emit(nothing(n));
    emit(nothing(n, 1, 2.0, 3LL));
    emit(some_of_six(0));
    emit(some_of_six(2, 5LL, 6LL));
    emit(some_of_six(6, 1LL, 2LL, 3LL, 4LL, 5LL, (long long)n));

    long long (*volatile pointer)(const char *, ...) = take;
    emit(pointer("i2lX", n, f2, 3LL, x));
    struct sixteen (*volatile returns)(struct sixteen, ...) = pair_of;
    emit(returns(x, x).b);
    long long (*volatile reads)(int, ...) = some_of_six;
    emit(reads(0));

    // An argument that is a call with arguments of its own
    emit(take("lil", take("ii", 1, 2), n, take("fX", 1.5, x)));
}
