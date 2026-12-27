// Values that nothing uses, computed from calls: the value is not needed, and the call is. A compiler that optimizes
// keeps only the call; without optimization the instructions that nothing uses are in the program.
extern void emit(long long value);

static int calls;
static long long order;

static __attribute__((noinline)) int count(int value)
{
    calls++;
    order = order * 7 + value;
    return value;
}

static __attribute__((noinline)) long long wide(int value) { return count(value); }
static __attribute__((noinline)) double real(int value) { return count(value); }

static int numbers[8];
static __attribute__((noinline)) int *place(int value) { return &numbers[count(value) & 7]; }

// Nothing in C, of no size
struct nothing {};
static struct nothing nowhere[8];

struct pair { int first, second; };
static struct pair pairs[4];

static void report(void)
{
    emit(calls);
    emit(order);
    calls = 0;
    order = 0;
}

// One instruction that nothing uses
static __attribute__((noinline)) void one(void)
{
    (void)!count(1);
    (void)(count(2) + 1);
    (void)(count(3) == 0);
    (void)-count(4);
    (void)(char)count(5);
    (void)(long long)count(6);
    (void)(wide(1) >> 3);
    (void)(real(2) * 0.5);
    (void)(real(3) < 1.0);
    (void)(int)real(4);
    (void)(count(5) % 3);
    (void)&numbers[count(6)];
    (void)&pairs[count(1)].second;
    (void)(place(2) + 1);
    (void)*place(3);
}

// Several, each used by the next, and the last by nothing
static __attribute__((noinline)) void several(void)
{
    (void)((count(1) + 1) * 3 == 2);
    (void)(((wide(2) ^ 5) << 2) - 1);
    (void)(char)((int)(real(3) + 1.0) | 1);
    (void)&numbers[(count(4) & 3) + 1];
    (void)!(long long)-(count(5) * 2);
    (void)(*place(6) + 1);
}

// Of two calls and more, in the order that the program has them in
static __attribute__((noinline)) void more(int value)
{
    int first = count(1);
    (void)(first + count(2));
    (void)(count(count(3) + 1) + 2);
    (void)(value && count(4));
    (void)(value ? count(5) : count(6));
    (void)((count(1), 1) + value);
    int kept = count(2);
    (void)(kept + 1);
    emit(kept);
}

// An index of what has no size: the address is that of the first, whatever the index
static __attribute__((noinline)) void sizeless(void)
{
    (void)&nowhere[count(1)];
    struct nothing *there = &nowhere[count(2)];
    emit(there != 0);
    there += wide(3);
    emit(there != 0);
}

// What atomic operations return, computed with and then not used
static __attribute__((noinline)) void atomics(void)
{
    static int shared = 5;
    (void)(__atomic_fetch_add(&shared, 2, __ATOMIC_SEQ_CST) + 1);
    (void)!__atomic_exchange_n(&shared, __atomic_load_n(&shared, __ATOMIC_ACQUIRE) * 3, __ATOMIC_SEQ_CST);
    (void)(__atomic_load_n(&shared, __ATOMIC_ACQUIRE) + count(1));
    emit(shared);
}

void run(void)
{
    one();
    report();
    several();
    report();
    more(1);
    report();
    more(0);
    report();
    sizeless();
    report();
    atomics();
    report();
}
