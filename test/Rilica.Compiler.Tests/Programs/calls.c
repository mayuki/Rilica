// Calls of every kind: recursion, through pointers, with structures by value, with a variable number of arguments.
extern void emit(long long value);

typedef __builtin_va_list va_list;
#define va_start(list, last) __builtin_va_start(list, last)
#define va_arg(list, type) __builtin_va_arg(list, type)
#define va_end(list) __builtin_va_end(list)
#define va_copy(to, from) __builtin_va_copy(to, from)

struct pair { long long first, second; };
struct big { long long values[6]; int tag; };
struct tiny { char c; };

static __attribute__((noinline)) long long fib(int n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }

static __attribute__((noinline)) int is_odd(unsigned n);
static __attribute__((noinline)) int is_even(unsigned n) { return n == 0 ? 1 : is_odd(n - 1); }
static __attribute__((noinline)) int is_odd(unsigned n) { return n == 0 ? 0 : is_even(n - 1); }

static __attribute__((noinline)) long long many(char a, short b, int c, long long d, unsigned char e, unsigned short f, unsigned g, unsigned long long h, long long i, long long j, long long k, long long l)
{
    return a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7LL * g + 8 * (long long)h + 9 * i + 10 * j + 11 * k + 12 * l;
}

static __attribute__((noinline)) struct pair make_pair(long long a, long long b)
{
    struct pair p = { a + b, a - b };
    return p;
}

static __attribute__((noinline)) struct big make_big(int tag)
{
    struct big b;
    for (int i = 0; i < 6; i++) b.values[i] = (long long)tag * (i + 1);
    b.tag = tag;
    return b;
}

static __attribute__((noinline)) long long sum_big(struct big b, struct pair p, struct tiny t)
{
    long long sum = b.tag + p.first * p.second + t.c;
    for (int i = 0; i < 6; i++) sum += b.values[i];
    // The callee owns its copy: the caller's must not change
    b.values[0] = -1;
    b.tag = -1;
    return sum;
}

static long long add(long long a, long long b) { return a + b; }
static long long subtract(long long a, long long b) { return a - b; }
static long long multiply(long long a, long long b) { return a * b; }
static int compare_ascending(const void *a, const void *b) { return *(const int *)a - *(const int *)b; }
static int compare_descending(const void *a, const void *b) { return *(const int *)b - *(const int *)a; }

static long long (*const operations[])(long long, long long) = { add, subtract, multiply };

static __attribute__((noinline)) void sort(int *items, int count, int (*compare)(const void *, const void *))
{
    for (int i = 1; i < count; i++) {
        int value = items[i], j = i;
        while (j > 0 && compare(&items[j - 1], &value) > 0) {
            items[j] = items[j - 1];
            j--;
        }
        items[j] = value;
    }
}

static __attribute__((noinline)) long long sum_ints(int count, ...)
{
    va_list list;
    long long sum = 0;
    va_start(list, count);
    for (int i = 0; i < count; i++) sum += va_arg(list, int);
    va_end(list);
    return sum;
}

static __attribute__((noinline)) long long vformat(const char *format, va_list list)
{
    long long sum = 0;
    for (; *format; format++) {
        switch (*format) {
        case 'i': sum = sum * 3 + va_arg(list, int); break;
        case 'u': sum = sum * 3 + va_arg(list, unsigned); break;
        case 'l': sum = sum * 3 + va_arg(list, long long); break;
        case 'p': sum = sum * 3 + *va_arg(list, long long *); break;
        case 'd': sum = sum * 3 + (long long)(va_arg(list, double) * 16); break;
        case 's': { struct pair p = va_arg(list, struct pair); sum = sum * 3 + p.first - p.second; break; }
        case 'b': { struct big b = va_arg(list, struct big); sum = sum * 3 + b.values[5] + b.tag; break; }
        case 'x': { __int128 x = va_arg(list, __int128); sum = sum * 3 + (long long)(x >> 64) + (long long)x; break; }
        }
    }
    return sum;
}

static __attribute__((noinline)) long long format(const char *format, ...)
{
    va_list list, again;
    va_start(list, format);
    va_copy(again, list);
    long long first = vformat(format, list);
    long long second = vformat(format, again);
    va_end(again);
    va_end(list);
    return first == second ? first : -1;
}

static __attribute__((noinline)) long long apply(long long (*function)(long long, long long), long long a, long long b) { return function(a, b); }

void run(void)
{
    emit(fib(20));
    emit(is_even(101) * 10 + is_odd(101));
    emit(many(-1, -2, -3, -4, 250, 65000, 4000000000u, 1ULL << 40, 9, 10, 11, 12));

    struct pair p = make_pair(100, 58);
    emit(p.first * 1000 + p.second);
    struct big b = make_big(7);
    struct tiny t = { 3 };
    emit(sum_big(b, p, t));
    emit(b.values[0] + b.tag);

    long long accumulator = 5;
    for (int i = 0; i < 9; i++) accumulator = operations[i % 3](accumulator, i + 2);
    emit(accumulator);
    emit(apply(multiply, 6, 7) + apply(subtract, 1, 2));

    int items[] = { 5, 3, 9, 1, 7, 2, 8 };
    sort(items, 7, compare_ascending);
    emit(items[0] * 100 + items[3] * 10 + items[6]);
    sort(items, 7, compare_descending);
    emit(items[0] * 100 + items[3] * 10 + items[6]);

    emit(sum_ints(0));
    emit(sum_ints(1, 42));
    emit(sum_ints(7, 1, -2, 3, -4, 5, -6, 7));
    long long pointed = 1234;
    __int128 wide = ((__int128)77 << 64) | 5;
    emit(format("iulpd", -5, 3000000000u, 1LL << 40, &pointed, 2.75));
    emit(format("isib", 1, p, 2, b));
    emit(format("lxil", 9LL, wide, 4, -9LL));
    emit(format(""));
}
