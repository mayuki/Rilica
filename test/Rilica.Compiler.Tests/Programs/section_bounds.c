// Tables that a program makes of what its files put in a section, and finds by the names that a linker defines for the
// start and the end of a section whose name could be C's.
extern void emit(long long value);
#define NOINLINE __attribute__((noinline))
#define IN(section_name) __attribute__((section(section_name), used))

struct command { int number; long long (*run)(long long); };

static NOINLINE long long twice(long long x) { return 2 * x; }
static NOINLINE long long square(long long x) { return x * x; }
static NOINLINE long long negated(long long x) { return -x; }

static const struct command first IN("commands") = { 1, twice };
static int count_one IN("counts") = 10;
static const struct command second IN("commands") = { 2, square };
static int count_two IN("counts") = 20;
static const struct command third IN("commands") = { 3, negated };
static char count_after = 5;

extern const struct command __start_commands[], __stop_commands[];
extern int __start_counts[], __stop_counts[];

// (a section that no file has: null, as the names are weak)
extern int __start_missing[] __attribute__((weak)), __stop_missing[] __attribute__((weak));

// An address in the image that is the start of a section, and one in it
static int *const start_of_counts = __start_counts;
static int *const second_count = __start_counts + 1;

static NOINLINE long long run_all(long long x)
{
    long long result = 0;
    for (const struct command *c = __start_commands; c < __stop_commands; c++)
    {
        result = result * 1000 + c->run(x) + c->number;
    }

    return result;
}

static NOINLINE int sum_of_counts(void)
{
    int sum = 0;
    for (int *p = __start_counts; p != __stop_counts; p++)
    {
        sum += *p;
        *p += 1;
    }

    return sum;
}

// Functions of a section: whether a function is one of them is asked of its address, as libc++ asks whether the
// program has its own operator new
extern char __start_defaults[], __stop_defaults[];
__attribute__((section("defaults"), weak, noinline)) long long replaceable(long long x) { return x + 1; }
__attribute__((section("defaults"), noinline)) long long another_of_them(long long x) { return x + 2; }
NOINLINE long long of_the_program(long long x) { return x + 3; }

static NOINLINE int is_default(long long (*function)(long long))
{
    unsigned long long at = (unsigned long long)(__UINTPTR_TYPE__)function;
    return at >= (unsigned long long)(__UINTPTR_TYPE__)__start_defaults && at < (unsigned long long)(__UINTPTR_TYPE__)__stop_defaults;
}

void run(void)
{
    emit(__stop_commands - __start_commands);
    emit(run_all(7));
    count_one = 11;
    emit(__stop_counts - __start_counts);
    emit(sum_of_counts());
    emit(sum_of_counts());
    emit(*start_of_counts);
    emit(*second_count);
    emit(count_after);
    emit(__start_missing == 0);
    emit(__stop_missing - __start_missing);
    emit(is_default(replaceable));
    emit(is_default(another_of_them));
    emit(is_default(of_the_program));
    emit(is_default(twice));
    emit(replaceable(1) + another_of_them(10) + of_the_program(100));

    // (as they were, for another run in the same program)
    count_one = 10;
    count_two = 20;
}
