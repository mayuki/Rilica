// The same byte feeds a repeated operand and a value carried across a branch and a loop back edge.
extern void emit(long long value);

static __attribute__((noinline)) unsigned walk(unsigned char *bytes, unsigned n, unsigned seed)
{
    unsigned a = seed, b = 1;
    for (unsigned i = 0; i < n; ++i) {
        unsigned at = (i * 3 + seed) & 15;
        unsigned lo = bytes[at], hi = bytes[at + 1];
        unsigned word = lo | (hi << 8);
        unsigned next = (word + b) * 13u;
        if (a & 1) {
            a = (a >> 1) + (next ^ (lo + lo));
            bytes[at] = (unsigned char)next;
            bytes[at + 1] = (unsigned char)(next >> 8);
        } else {
            a = (a >> 1) ^ (b + word);
            bytes[at] = (unsigned char)a;
        }
        b = (a & 4) ? next : b + hi;
    }
    return a ^ b;
}

void run(void)
{
    unsigned char bytes[17];
    for (unsigned i = 0; i < 17; ++i) bytes[i] = (unsigned char)(37 * i + 3);
    for (unsigned i = 0; i < 40; ++i) emit(walk(bytes, i, 17 * i));
}
