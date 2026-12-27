// setjmp and longjmp: a function is gone back to from the functions it called, with the values it had.
extern void emit(long long value);

// A buffer that is large enough for every host's, and aligned as the strictest of them asks. The functions are
// declared here and not by a header: a program without a C library has none.
typedef struct { _Alignas(16) long long words[64]; } jump_buffer;

__attribute__((returns_twice)) int setjmp(jump_buffer *buffer);
__attribute__((noreturn)) void longjmp(jump_buffer *buffer, int value);
__attribute__((returns_twice)) int _setjmp(jump_buffer *buffer);
__attribute__((noreturn)) void _longjmp(jump_buffer *buffer, int value);

static __attribute__((noinline)) long long mix(long long value)
{
    value ^= value >> 13;
    value *= 0x2545F4914F6CDD1DLL;
    return value ^ (value >> 29);
}

static __attribute__((noinline, noreturn)) void leave(jump_buffer *buffer, int value)
{
    longjmp(buffer, value);
}

static __attribute__((noinline)) void leave_if(jump_buffer *buffer, int value, int condition)
{
    if (condition) longjmp(buffer, value);
}

// The value that setjmp returns: 0 at first, then what longjmp was given, and 1 where that is 0.
static __attribute__((noinline)) long long values(int given)
{
    jump_buffer buffer;
    int result = setjmp(&buffer);
    if (result == 0) {
        emit(100);
        leave(&buffer, given);
    }
    return result;
}

// Through frames that have variables of their own on the program's stack.
static __attribute__((noinline)) long long deep(jump_buffer *buffer, int depth, long long seed)
{
    long long frame[6];
    for (int i = 0; i < 6; i++) frame[i] = mix(seed + i);
    if (depth == 0) leave(buffer, (int)(frame[2] & 0xff) + 2);
    return deep(buffer, depth - 1, frame[1]) + frame[5];
}

static __attribute__((noinline)) long long through_frames(int depth, long long seed)
{
    jump_buffer buffer;
    long long before = mix(seed);
    int result = setjmp(&buffer);
    if (result == 0) return deep(&buffer, depth, seed);
    return before + result;
}

// What was computed before setjmp is there after the jump, though nothing but the code after the jump reads it and
// the code before the jump has values enough of its own to take the place of it.
static __attribute__((noinline)) long long kept(long long seed)
{
    jump_buffer buffer;
    long long a = mix(seed), b = mix(a) ^ seed, c = a * 31 + b;
    double d = (double)(seed % 1000) * 0.75;
    volatile long long cell = 0;
    volatile long long *pointer = &cell;
    if (setjmp(&buffer) == 0) {
        long long t = mix(seed + 1), u = mix(t ^ 3), v = mix(u + t), w = mix(v * 5 + u), x = mix(w - t);
        double e = (double)(t % 100) * 1.5;
        *pointer = t ^ u ^ v ^ w ^ x;
        leave(&buffer, (int)(e + (double)(x & 15)) + 1);
    }
    return a + b * 3 + c * 7 + (long long)(d * 4.0) + (pointer == &cell) + (*pointer & 0xffff);
}

// The same where the code that reads it comes first, and the values that would take its place are made after it;
// and where one of those begins as what is kept, and is then counted on in a loop.
static __attribute__((noinline)) long long kept_first(long long seed)
{
    jump_buffer buffer;
    long long a = mix(seed), b = mix(a + 1);
    double d = (double)(seed % 64) + 0.25;
    int result = setjmp(&buffer);
    if (result != 0) return a + b * 3 + (long long)(d * 8.0) + result;
    long long t = mix(seed + 1), u = mix(t ^ 3), v = mix(u + t), w = mix(v + 9);
    double e = (double)(t % 32) * 2.5, f = e + (double)(u % 8);
    leave(&buffer, (int)((t ^ u ^ v ^ w) & 7) + (int)f % 3 + 1);
}

static __attribute__((noinline)) long long kept_apart(long long seed, int rounds)
{
    jump_buffer buffer;
    long long a = mix(seed);
    if (setjmp(&buffer) != 0) return a;
    long long p = a;
    for (int i = 0; i < rounds; i++) p = mix(p + i);
    leave(&buffer, (int)(p & 7) + 1);
}

// A variable that is written between setjmp and the jump keeps what was written when it is volatile.
static __attribute__((noinline)) long long counted(int rounds)
{
    jump_buffer buffer;
    volatile int count = 0;
    volatile long long total = 0;
    int result = setjmp(&buffer);
    total = total + result * 10 + count;
    if (count < rounds) {
        count = count + 1;
        leave(&buffer, count * 3);
    }
    return total;
}

// A call of setjmp in a loop, each time into the same buffer, and jumps from where the loop is.
static __attribute__((noinline)) long long looped(int rounds)
{
    jump_buffer buffer;
    volatile long long total = 0;
    for (volatile int i = 0; i < rounds; i++) {
        int result = setjmp(&buffer);
        if (result != 0) {
            total = total + result;
            continue;
        }
        total = total + mix(i) % 7;
        leave_if(&buffer, i + 20, i % 3 != 1);
        total = total + 1000;
    }
    return total;
}

// Two places of one function that are gone back to, and a switch of what setjmp returns.
static __attribute__((noinline)) long long two_places(int which, long long seed)
{
    jump_buffer first, second;
    volatile long long total = seed;
    switch (setjmp(&first)) {
    case 0:
        break;
    case 1:
        return total + 1;
    case 2:
        total = total * 2;
        leave(&second, 9);
    default:
        return total + 3;
    }

    int result = _setjmp(&second);
    if (result != 0) return total * 100 + result;
    total = total + 5;
    if (which == 0) leave(&first, 1);
    if (which == 1) leave(&first, 2);
    if (which == 2) _longjmp(&second, 4);
    if (which == 3) leave(&first, 77);
    return total;
}

// A function that is gone back to, called by another that is: a jump goes to the one its buffer is of, past the other.
static jump_buffer outer_buffer;

static __attribute__((noinline)) long long inner(int which, long long seed)
{
    jump_buffer buffer;
    long long own = mix(seed);
    int result = setjmp(&buffer);
    if (result != 0) return own % 1000 + result;
    if (which == 0) leave(&outer_buffer, 11);
    if (which == 1) leave(&buffer, 12);
    return own % 1000;
}

static __attribute__((noinline)) long long outer(int which, long long seed)
{
    long long own = mix(seed + 1);
    int result = setjmp(&outer_buffer);
    if (result != 0) return own % 1000 + result * 1000;
    return inner(which, seed) + 500000;
}

// Every call of a function that calls itself has its own place to go back to.
static jump_buffer levels[6];

static __attribute__((noinline)) long long level(int depth, int target, long long seed)
{
    long long own = mix(seed + depth);
    int result = setjmp(&levels[depth]);
    if (result != 0) return (own & 0xfff) + result * 10000 + depth * 1000000;
    if (depth == 5) leave(&levels[target], target + 1);
    return level(depth + 1, target, seed) + 1;
}

// A buffer that is copied is a buffer.
static __attribute__((noinline)) long long copied(long long seed)
{
    jump_buffer buffer, copy;
    long long before = mix(seed);
    int result = setjmp(&buffer);
    if (result != 0) return before % 100 + result;
    copy = buffer;
    for (int i = 0; i < 64; i++) buffer.words[i] = 0;
    leave(&copy, 40);
}

// The program's stack is where it was: the frames that a jump passes are given back, and so is an array of a size
// that is known only when the function runs. Without that, this would run out of the stack.
static __attribute__((noinline)) long long sum_to(jump_buffer *buffer, int depth, int length, long long seed)
{
    char bytes[length];
    for (int i = 0; i < length; i++) bytes[i] = (char)(seed + i);
    if (depth == 0) leave(buffer, (bytes[length - 1] & 7) + 1);
    return sum_to(buffer, depth - 1, length, seed + bytes[0]) + bytes[1];
}

static __attribute__((noinline)) long long stack_kept(int rounds, int length)
{
    jump_buffer buffer;
    volatile int round = 0;
    volatile long long total = 0;
    int result = setjmp(&buffer);
    total = total + result;
    if (round < rounds) {
        long long items[length];
        for (int i = 0; i < length; i++) items[i] = mix(round + i);
        round = round + 1;
        total = total + (items[length / 2] & 3);
        sum_to(&buffer, 8, 96, items[0]);
    }
    return total;
}

// The function that jumps, called through a pointer.
static __attribute__((noinline)) long long through_pointer(void (*jump)(jump_buffer *, int), int value)
{
    jump_buffer buffer;
    int result = setjmp(&buffer);
    if (result == 0) jump(&buffer, value);
    return result;
}

// What a function returns after a jump: a number that is no integer, and a structure.
struct triple { long long first; double second; long long third; };

static __attribute__((noinline)) double returns_double(double seed)
{
    jump_buffer buffer;
    double before = seed * 1.25;
    if (setjmp(&buffer) == 0) leave(&buffer, 1);
    return before + 0.5;
}

static __attribute__((noinline)) struct triple returns_structure(long long seed)
{
    jump_buffer buffer;
    struct triple value = { seed, (double)seed * 0.5, 0 };
    volatile long long third = 0;
    int result = setjmp(&buffer);
    if (result < 3) {
        third = third + result + 1;
        leave(&buffer, result + 1);
    }
    value.first = value.first + result;
    value.third = third;
    return value;
}

// A jump out of a loop that has run for a while, back to before it: the loop's variables begin anew.
static __attribute__((noinline)) long long restarted(int limit)
{
    jump_buffer buffer;
    volatile int restarts = 0;
    long long total = 0;
    if (setjmp(&buffer) != 0) restarts = restarts + 1;
    total = 0;
    for (int i = 0; i < limit; i++) {
        total += mix(i + restarts) & 0xff;
        if (i == limit / 2 && restarts < 3) leave(&buffer, 1);
    }
    return total + restarts * 100000;
}

// An interpreter whose instructions are gone to by the addresses of their labels, from a table, and which is gone back to:
// the failed instruction is left, and the next one follows. (A jump by the table and one by a label's own address, before
// the place is noted and after it.)
static __attribute__((noinline)) long long interpreted(const unsigned char *code, long long value)
{
    static void *const table[] = { &&op_add, &&op_fail, &&op_double, &&op_again, &&op_halt };
    jump_buffer buffer;
    volatile int next = 0;
    volatile long long kept = value;
    void *volatile first = &&begin;
    goto *first;
op_halt:
    return kept;
begin:
    if (setjmp(&buffer) != 0) kept = kept * 10 + 1;
    goto *table[code[next]];
op_add:
    kept = kept + code[next + 1];
    next = next + 2;
    goto *table[code[next]];
op_fail:
    next = next + 1;
    leave_if(&buffer, 1, kept & 1);
    goto *table[code[next]];
op_double:
    kept = kept * 2;
    next = next + 1;
    goto *table[code[next]];
op_again:
    // (a second place, in a block that a table leads to)
    next = next + 1;
    if (setjmp(&buffer) == 0) leave(&buffer, 2);
    kept = kept - 3;
    goto *table[code[next]];
}

void run(void)
{
    emit(values(5));
    emit(values(0));
    emit(values(-3));
    emit(through_frames(0, 11));
    emit(through_frames(12, 12));
    emit(kept(1234567));
    emit(kept(-99));
    emit(kept_first(31));
    emit(kept_first(-7));
    emit(kept_apart(5, 9));
    emit(counted(6));
    emit(looped(10));
    for (int which = 0; which < 5; which++) emit(two_places(which, 41));
    for (int which = 0; which < 3; which++) emit(outer(which, 7));
    for (int target = 0; target < 6; target++) emit(level(0, target, 3));
    emit(copied(77));
    emit(stack_kept(2000, 300));
    emit(through_pointer(longjmp, 6));
    emit(through_pointer(leave, 8));
    emit((long long)(returns_double(3.0) * 1000.0));
    struct triple value = returns_structure(21);
    emit(value.first);
    emit((long long)(value.second * 100.0));
    emit(value.third);
    emit(restarted(200));
    emit(interpreted((const unsigned char[]){ 0, 5, 2, 4 }, 1));
    emit(interpreted((const unsigned char[]){ 0, 6, 1, 2, 3, 0, 9, 1, 2, 4 }, 1));
    emit(interpreted((const unsigned char[]){ 3, 1, 1, 0, 7, 4 }, 4));
}
