// A function by another name of it, as a C library gives a function its public and its internal name, and a hook
// that nothing has taken its default: a call of the name is a call of the function.
extern void emit(long long value);

static __attribute__((noinline)) long long by_default(long long value) { return value + 1; }
long long hook(long long) __attribute__((weak, alias("by_default")));

__attribute__((noinline)) long long internal_twice(long long value) { return value * 2; }
long long twice(long long) __attribute__((alias("internal_twice")));

// Names whose address nothing takes: the function is in no table, and is called all the same
static __attribute__((noinline)) long long nothing_more(long long value) { return value - 3; }
long long quiet_hook(long long) __attribute__((weak, alias("nothing_more")));
long long quiet(long long) __attribute__((alias("nothing_more")));

static __attribute__((noinline)) long long apply(long long (*function)(long long), long long value) { return function(value); }

void run(void)
{
    emit(hook(41));
    emit(twice(21));
    emit(internal_twice(4));
    emit(quiet_hook(10) + quiet(100));

    // The names are one function: one address
    emit(apply(hook, 1) + apply(twice, 5));
    emit(twice == internal_twice);
    emit(hook != 0);
}
