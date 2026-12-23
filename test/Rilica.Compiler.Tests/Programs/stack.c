// The program's own stack: variables whose address is taken, of fixed and of variable size, and their alignment.
extern void emit(long long value);

static __attribute__((noinline)) void fill(long long *items, int count, long long seed)
{
    for (int i = 0; i < count; i++) items[i] = seed * (i + 1) + i;
}

static __attribute__((noinline)) long long sum(const long long *items, int count)
{
    long long total = 0;
    for (int i = 0; i < count; i++) total += items[i];
    return total;
}

static __attribute__((noinline)) long long variable(int count, long long seed)
{
    long long items[count];
    fill(items, count, seed);
    long long total = sum(items, count);
    if (count > 3) {
        char inner[count * 2];
        for (int i = 0; i < count * 2; i++) inner[i] = (char)(seed + i);
        for (int i = 0; i < count * 2; i++) total += inner[i];
    }
    return total + sizeof(items);
}

static __attribute__((noinline)) long long loop_of_arrays(int rounds)
{
    long long total = 0;
    for (int round = 1; round <= rounds; round++) {
        long long items[round * 3];
        fill(items, round * 3, round);
        total += sum(items, round * 3);
    }
    return total;
}

static __attribute__((noinline)) long long deep(int depth, long long seed)
{
    long long frame[8];
    fill(frame, 8, seed);
    if (depth == 0) return sum(frame, 8);
    long long below = deep(depth - 1, seed + frame[3]);
    return below + sum(frame, 8) % 1000;
}

static __attribute__((noinline)) long long aligned(long long seed)
{
    _Alignas(64) long long wide[4];
    _Alignas(32) char small;
    long long plain;
    fill(wide, 4, seed);
    small = (char)seed;
    plain = seed * 2;
    return sum(wide, 4) + small + plain + ((unsigned long long)wide % 64) + ((unsigned long long)&small % 32);
}

static __attribute__((noinline)) long long big_frame(long long seed)
{
    long long items[5000];
    fill(items, 5000, seed);
    return sum(items, 5000) + items[4999];
}

static __attribute__((noinline)) void out_parameters(long long in, long long *doubled, int *low, char *sign)
{
    *doubled = in * 2;
    *low = (int)in;
    *sign = in < 0 ? -1 : 1;
}

void run(void)
{
    for (int count = 1; count < 40; count += 5) emit(variable(count, count * 7));
    emit(loop_of_arrays(20));
    emit(deep(50, 3));
    emit(aligned(5));
    emit(aligned(-5));
    emit(big_frame(11));
    long long doubled; int low; char sign;
    out_parameters(-0x100000003LL, &doubled, &low, &sign);
    emit(doubled + low + sign);
    // The stack is where it was: a second pass gives what the first gave
    emit(variable(17, 3) - variable(17, 3) + deep(10, 1) - deep(10, 1));
}
