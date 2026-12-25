// A loop that runs the instructions of a small machine: one large function, whose variables every case reads and
// some cases write, with loops and returns inside the cases and labels that several of them go to.
extern void emit(long long value);

enum { HALT, PUSH, ADD, MUL, MIX, FILL, SUM, JUMP_IF, CALL, SCALE, SWAP, CHECK, COUNT_BITS, SORT, FAIL_IF, LAST, WIDE, FOLD };

static long long memory[64];

static __attribute__((noinline)) long long helper(long long a, long long b)
{
    return a * 31 + (b ^ (a >> 3));
}

static __attribute__((noinline)) long long machine(const int *code, int length, long long seed)
{
    long long stack[16];
    long long acc = seed, other = 1, last = -1;
    double scale = 1.5;
    unsigned steps = 0;
    int sp = 0, pc = 0, flags = 0, written = 0;
    for (;;) {
        if (pc < 0 || pc >= length) goto bad_pc;
        int op = code[pc], arg = code[pc + 1];
        pc += 2;
        steps++;
        switch (op) {
        case HALT:
            emit(steps);
            return acc + other + last + (long long)scale + flags;
        case PUSH:
            if (sp >= 16) goto overflow;
            stack[sp++] = acc;
            acc = arg;
            break;
        case ADD:
            if (sp == 0) goto underflow;
            acc += stack[--sp];
            flags = acc < 0 ? flags | 1 : flags & ~1;
            break;
        case MUL:
            if (sp == 0) goto underflow;
            acc *= stack[--sp];
            if (acc == 0) flags |= 2;
            break;
        case MIX: {
            long long t = acc;
            for (int i = 0; i < arg; i++) {
                t = (t << 5) ^ (t >> 7) ^ other;
                other += t & 0xff;
                if ((t & 3) == 0) { t += i; } else if ((t & 3) == 1) { t -= other; } else { t ^= 0x5555; }
            }
            acc = t;
            break;
        }
        case FILL:
            for (int i = 0; i < 64; i++) {
                memory[i] = acc + (long long)i * arg;
                if ((i & 7) == 7) acc = helper(acc, memory[i]);
            }
            written = 1;
            break;
        case SUM: {
            long long s = 0;
            int from = arg & 63;
            for (int i = from; i < 64; i++) {
                s += memory[i];
                if (s > 1000000000000LL) { s >>= 4; flags |= 4; }
            }
            other ^= s;
            acc += s & 0xffff;
            break;
        }
        case JUMP_IF:
            if (acc & 1) {
                if (arg < 0 && steps > 400) goto too_long;
                pc += arg * 2;
            }
            acc >>= 1;
            break;
        case CALL:
            acc = helper(acc, other);
            other = helper(other, arg);
            if (written) last = memory[(unsigned long long)acc % 64];
            break;
        case SCALE:
            scale = scale * 1.25 + arg;
            if (scale > 1000.0) scale /= 7.0;
            acc += (long long)(scale * 3.0);
            break;
        case SWAP: {
            long long t = acc;
            acc = other;
            other = t;
            if (sp >= 2) {
                t = stack[sp - 1];
                stack[sp - 1] = stack[sp - 2];
                stack[sp - 2] = t;
            }
            break;
        }
        case CHECK:
            if (acc == arg) return -7;
            if (sp > 12) { emit(sp); return other; }
            flags ^= 8;
            break;
        case COUNT_BITS: {
            unsigned long long v = (unsigned long long)acc;
            int bits = 0;
            while (v) { bits += (int)(v & 1); v >>= 1; }
            last = bits;
            acc ^= (long long)bits << arg;
            break;
        }
        case SORT:
            for (int i = 1; i < sp; i++) {
                long long key = stack[i];
                int j = i - 1;
                while (j >= 0 && stack[j] > key) { stack[j + 1] = stack[j]; j--; }
                stack[j + 1] = key;
            }
            if (sp > 0) acc ^= stack[0];
            break;
        case FAIL_IF:
            if ((acc & 0xff) == arg) goto failed;
            break;
        case LAST:
            last = acc + arg;
            break;
        case WIDE: {
            unsigned long long high = (unsigned long long)acc >> 32, low = (unsigned long long)acc & 0xffffffffu;
            unsigned long long product = high * (unsigned)arg + ((low * (unsigned)arg) >> 32);
            other += (long long)product;
            acc = (long long)(low * (unsigned)arg) ^ (long long)(product << 1);
            break;
        }
        case FOLD:
            while (sp > 0) {
                acc = helper(acc, stack[--sp]);
                if (acc & 0x10) other++;
            }
            break;
        default:
            goto bad_op;
        }
    }

overflow:
    emit(-1);
    return acc - sp;
underflow:
    emit(-2);
    return other;
too_long:
    emit(-3);
    return steps;
bad_pc:
    emit(-4);
    return pc;
bad_op:
    emit(-5);
    return last;
failed:
    emit(-6);
    return flags + acc;
}

void run(void)
{
    static const int first[] = {
        PUSH, 7, PUSH, 9, MIX, 5, ADD, 0, FILL, 3, SUM, 10, CALL, 4, SCALE, 2, PUSH, 11, PUSH, -4, SWAP, 0,
        COUNT_BITS, 3, SORT, 0, WIDE, 12345, LAST, 5, JUMP_IF, 1, MUL, 0, CHECK, 99, FOLD, 0, MIX, 9, SUM, 0, HALT, 0,
    };
    static const int loops[] = {
        PUSH, 3, MIX, 2, JUMP_IF, -2, CALL, 1, JUMP_IF, -4, SCALE, 9, HALT, 0,
    };
    static const int under[] = { PUSH, 1, ADD, 0, ADD, 0, HALT, 0 };
    static const int over[] = {
        PUSH, 1, PUSH, 2, PUSH, 3, PUSH, 4, PUSH, 5, PUSH, 6, PUSH, 7, PUSH, 8, PUSH, 9, PUSH, 10, PUSH, 11, PUSH, 12,
        PUSH, 13, CHECK, 0, HALT, 0,
    };
    static const int full[] = {
        PUSH, 1, PUSH, 2, PUSH, 3, PUSH, 4, PUSH, 5, PUSH, 6, PUSH, 7, PUSH, 8, PUSH, 9, PUSH, 10, PUSH, 11, PUSH, 12,
        SORT, 0, PUSH, 13, PUSH, 14, PUSH, 15, PUSH, 16, PUSH, 17, HALT, 0,
    };
    static const int wrong[] = { PUSH, 5, 77, 0, HALT, 0 };
    static const int fails[] = { PUSH, 5, LAST, 1, FAIL_IF, 5, HALT, 0 };
    static const int same[] = { PUSH, 42, CHECK, 42, HALT, 0 };
    static const int off[] = { PUSH, 1, JUMP_IF, 40, HALT, 0 };
    for (long long seed = 1; seed < 40; seed += 13) {
        emit(machine(first, sizeof first / sizeof first[0], seed));
        emit(machine(loops, sizeof loops / sizeof loops[0], seed));
    }
    emit(machine(under, sizeof under / sizeof under[0], 3));
    emit(machine(over, sizeof over / sizeof over[0], 3));
    emit(machine(full, sizeof full / sizeof full[0], 3));
    emit(machine(wrong, sizeof wrong / sizeof wrong[0], 3));
    emit(machine(fails, sizeof fails / sizeof fails[0], 3));
    emit(machine(same, sizeof same / sizeof same[0], 3));
    emit(machine(off, sizeof off / sizeof off[0], 3));
}
