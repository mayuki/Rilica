// A loop with two back edges and a switch that shares a destination across cases.
extern void emit(long long value);

static __attribute__((noinline)) unsigned walk(unsigned n, unsigned step)
{
    unsigned acc = n;
    for (unsigned i = 0; i < n; ++i) {
        unsigned j = step;
        do {
            switch ((acc ^ j) & 7) {
            case 0:
            case 2:
                acc += i + 3;
                continue;
            case 1:
                acc ^= j;
                break;
            default:
                acc = acc * 13 + j;
            }
            if (acc & 128) break;
        } while (--j);
        if (acc & 1) acc ^= 0x2357;
    }
    return acc;
}

void run(void)
{
    for (unsigned i = 1; i < 40; ++i)
        emit(walk(i, (i % 7) + 1));
}
