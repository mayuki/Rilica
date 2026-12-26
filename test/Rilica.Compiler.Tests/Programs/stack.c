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

// Blocks that stay until the function returns, with arrays between them that do not
struct block { struct block *next; long long items[]; };

static __attribute__((noinline)) long long chain(int count)
{
    struct block *last = 0;
    long long total = 0;
    for (int i = 1; i <= count; i++) {
        struct block *block = __builtin_alloca(sizeof(struct block) + i * sizeof(long long));
        block->next = last;
        fill(block->items, i, i);
        last = block;
        {
            long long between[i * 5];
            fill(between, i * 5, 3);
            total += sum(between, i * 5) % 1000;
        }
    }
    int i = count;
    for (struct block *block = last; block; block = block->next, i--) total = total * 3 + sum(block->items, i);
    return total + i;
}

// Arrays that grow and shrink inside of one that stays, and the same again after it
static __attribute__((noinline)) long long nested(int count, long long seed)
{
    long long total = 0;
    for (int round = 0; round < 3; round++) {
        long long kept[count + round];
        fill(kept, count + round, seed);
        for (int size = 1; size < 4000; size = size * 3 + round) {
            long long outer[size];
            fill(outer, size, size);
            for (int part = size; part > 0; part /= 4) {
                long long inner[part];
                fill(inner, part, -part);
                total += sum(inner, part) + sum(outer, size) % 100;
            }
        }
        total = total * 5 + sum(kept, count + round);
    }
    return total;
}

static __attribute__((noinline)) long long aligned_of_any_size(int count, long long seed)
{
    long long total = 0;
    for (int i = 1; i <= count; i++) {
        long long *wide = __builtin_alloca_with_align(i * sizeof(long long), 128 * 8);
        long long *plain = __builtin_alloca(i * sizeof(long long));
        fill(wide, i, seed);
        fill(plain, i, seed + 1);
        total += sum(wide, i) - sum(plain, i) + ((unsigned long long)wide % 128) + ((unsigned long long)plain % 16);
    }
    return total;
}

static __attribute__((noinline)) long long aligned_to_a_page(int depth, long long seed)
{
    _Alignas(4096) long long page[3];
    _Alignas(16) char small[5];
    fill(page, 3, seed);
    for (int i = 0; i < 5; i++) small[i] = (char)(seed + i);
    long long below = depth ? aligned_to_a_page(depth - 1, seed + 1) : 0;
    return below + sum(page, 3) + small[4] + ((unsigned long long)page % 4096) + ((unsigned long long)small % 16);
}

// How far a function's frame is from another: a program ends a recursion by it before the stack does (1), and not only
// when it has gone as deep as it was asked to (0)
static __attribute__((noinline)) int nest(const char *start, long long room, int left)
{
    long long frame[8];
    const char *here = __builtin_frame_address(0);
    fill(frame, 8, left);
    if ((here < start ? start - here : here - start) > room) return 1;
    return left == 0 ? 0 : nest(start, room, left - 1) + (frame[3] == 1);
}

// The frame is where the program's variables are, whose addresses a program compares with it
static __attribute__((noinline)) int is_near(const char *variable)
{
    const char *here = __builtin_frame_address(0);
    return (here < variable ? variable - here : here - variable) < 100000;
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
    emit(chain(30));
    emit(nested(9, 4));
    emit(aligned_of_any_size(20, 6));
    emit(aligned_to_a_page(5, 7));
    emit(nest(__builtin_frame_address(0), 5000, 1000));
    emit(is_near(&sign));
    // The stack is where it was: a second pass gives what the first gave
    emit(variable(17, 3) - variable(17, 3) + deep(10, 1) - deep(10, 1));
}
