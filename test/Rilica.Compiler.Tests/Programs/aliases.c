// A function by another name of it, as a C library gives a function its public and its internal name, and a hook
// that nothing has taken its default: a call of the name is a call of the function.
extern void emit(long long value);

// (clang has no such attribute where a program is Mach-O, though the format and the assembler have what it does: the
// native program of macOS is written with that, and is the only one that is. The names are declared as weak ones,
// for clang not to take two names for two addresses)
#ifdef __APPLE__
#define ALIAS(name, function) __attribute__((weak)); __asm__(".globl _" #name "\n.set _" #name ", _" #function)
#define WEAK_ALIAS ALIAS
#define NAMED __attribute__((used))
#else
#define ALIAS(name, function) __attribute__((alias(#function)))
#define WEAK_ALIAS(name, function) __attribute__((weak, alias(#function)))
#define NAMED
#endif

static NAMED __attribute__((noinline)) long long by_default(long long value) { return value + 1; }
long long hook(long long) WEAK_ALIAS(hook, by_default);

__attribute__((noinline)) long long internal_twice(long long value) { return value * 2; }
long long twice(long long) ALIAS(twice, internal_twice);

// Names whose address nothing takes: the function is in no table, and is called all the same
static NAMED __attribute__((noinline)) long long nothing_more(long long value) { return value - 3; }
long long quiet_hook(long long) WEAK_ALIAS(quiet_hook, nothing_more);
long long quiet(long long) ALIAS(quiet, nothing_more);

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
