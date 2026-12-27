// The loop of an interpreter whose stack has a size that is known only when it is called, as QuickJS's has: a function that is
// too large for one method where the limits are small, and whose cases allocate memory that lasts until the case ends, or until
// the function returns.
extern void emit(long long value);

typedef unsigned long long word;

enum { HALT, PUSH, ADD, REVERSE, KEEP, WALK, GROW, MIX, NEST, RETURN_IF, LOOP };

struct kept {
    struct kept *next;
    int count;
    word values[];
};

static __attribute__((noinline)) word sum_of(const word *values, int count)
{
    word sum = 0;
    for (int i = 0; i < count; i++) sum = sum * 7 + values[i];
    return sum;
}

// Overwrites the memory below the caller's, where a frame that is gone would have been
static __attribute__((noinline)) word trample(int depth, word value)
{
    word local[24];
    for (int i = 0; i < 24; i++) local[i] = value ^ (i * 0x0101010101010101ULL);
    if (depth > 0) value += trample(depth - 1, value + 1);
    return value + sum_of(local, 24) % 11;
}

static __attribute__((noinline)) word run_code(const int *code, int length, int slots, int depth, word seed)
{
    word stack[slots + 4];
    struct kept *all = 0;
    word acc = seed, other = 3, turns = 0;
    int sp = 0, pc = 0;
    for (int i = 0; i < slots + 4; i++) stack[i] = -i;
    while (pc + 1 < length) {
        int op = code[pc], arg = code[pc + 1];
        pc += 2;
        switch (op) {
        case HALT:
            emit(sum_of(stack, slots + 4));
            return acc + other + turns;
        case PUSH:
            stack[sp] = acc;
            sp = (sp + 1) % (slots + 4);
            acc = arg;
            break;
        case ADD:
            sp = (sp + slots + 3) % (slots + 4);
            acc += stack[sp];
            break;
        case REVERSE: {
            // Memory that ends with the case
            word copy[arg + slots];
            for (int i = 0; i < arg + slots; i++) copy[i] = acc + i * other;
            for (int i = 0, j = arg + slots - 1; i < j; i++, j--) {
                word t = copy[i];
                copy[i] = copy[j];
                copy[j] = t;
            }
            acc ^= sum_of(copy, arg + slots);
            other += copy[arg / 2] & 0xff;
            break;
        }
        case KEEP: {
            // Memory that is there until the function returns
            struct kept *kept = __builtin_alloca(sizeof(struct kept) + (arg + 1) * sizeof(word));
            kept->next = all;
            kept->count = arg + 1;
            for (int i = 0; i <= arg; i++) {
                kept->values[i] = acc * (i + 1) + turns;
                if ((kept->values[i] & 3) == 1) other ^= i; else other += i * 3;
            }
            all = kept;
            acc += trample(2, acc);
            break;
        }
        case WALK: {
            int seen = 0;
            for (struct kept *kept = all; kept; kept = kept->next) {
                acc = acc * 31 + sum_of(kept->values, kept->count);
                for (int i = 0; i < kept->count; i++) kept->values[i] += arg + seen;
                seen++;
            }
            other = other * 5 + seen;
            break;
        }
        case GROW:
            for (int i = 1; i <= arg; i++) {
                word *more = __builtin_alloca(i * 8);
                for (int k = 0; k < i; k++) more[k] = acc + k;
                acc = sum_of(more, i) + i;
                stack[(sp + i) % (slots + 4)] ^= more[i - 1];
            }
            break;
        case MIX:
            for (int i = 0; i < arg; i++) {
                acc = (acc << 5) ^ (acc >> 7) ^ other;
                other += acc & 0xff;
                if ((acc & 3) == 0) { acc += i; } else if ((acc & 3) == 1) { acc -= other; } else { acc ^= 0x5555; }
            }
            break;
        case NEST:
            if (depth > 0) {
                acc += run_code(code, length, slots + arg, depth - 1, acc & 0xffff);
                other ^= stack[sp];
            }
            break;
        case RETURN_IF:
            if ((acc & 0xf) == arg) {
                word rest[2] = { acc, other };
                return sum_of(rest, 2) - sum_of(stack, slots);
            }
            break;
        case LOOP:
            if (++turns % 5) pc += arg;
            break;
        default:
            return -op;
        }
    }
    return sum_of(stack, slots + 4) - acc;
}

void run(void)
{
    static const int all[] = {
        PUSH, 5, KEEP, 3, MIX, 4, REVERSE, 9, KEEP, 20, WALK, 2, ADD, 0, GROW, 12, NEST, 3, WALK, 1, LOOP, -20, REVERSE, 1, HALT, 0,
    };
    static const int ends[] = { PUSH, 7, KEEP, 1, RETURN_IF, 3, MIX, 1, WALK, 0, LOOP, -8, PUSH, 1 };
    static const int wrong[] = { PUSH, 7, KEEP, 1, 99, 0 };
    for (int slots = 0; slots < 40; slots += 13) {
        for (word seed = 1; seed < 30; seed += 9) {
            emit(run_code(all, sizeof all / sizeof all[0], slots, 2, seed));
            emit(run_code(ends, sizeof ends / sizeof ends[0], slots, 0, seed));
        }
        emit(run_code(wrong, sizeof wrong / sizeof wrong[0], slots, 0, 1));
    }
}
