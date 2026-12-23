// Loops, switches of every shape, gotos and computed gotos.
extern void emit(long long value);

static __attribute__((noinline)) int dense(int v)
{
    switch (v) {
    case 0: return 11;
    case 1: return 22;
    case 2: return 33;
    case 3: return 44;
    case 4: return 55;
    case 5: return 66;
    case 7: return 88;
    default: return -1;
    }
}

static __attribute__((noinline)) int sparse(int v)
{
    switch (v) {
    case -1000000: return 1;
    case -5: return 2;
    case 0: return 3;
    case 17: return 4;
    case 1000: return 5;
    case 65536: return 6;
    case 2000000000: return 7;
    default: return 0;
    }
}

static __attribute__((noinline)) int wide(long long v)
{
    switch (v) {
    case 0x100000000LL: return 1;
    case 0x100000001LL: return 2;
    case 0x100000002LL: return 3;
    case 0x100000003LL: return 4;
    case 0x100000004LL: return 5;
    case -1LL: return 6;
    case 1LL: return 7;
    case 0x7FFFFFFFFFFFFFFFLL: return 8;
    default: return 0;
    }
}

static __attribute__((noinline)) int narrow(unsigned char v)
{
    switch (v) {
    case 200: return 1;
    case 201: return 2;
    case 202: return 3;
    case 203: return 4;
    case 255: return 5;
    case 0: return 6;
    default: return 0;
    }
}

static __attribute__((noinline)) long long fallthrough(int v)
{
    long long sum = 0;
    switch (v & 7) {
    case 0: sum += 1;
    case 1: sum += 10;
    case 2: sum += 100; break;
    case 3: sum += 1000;
    case 4:
    case 5: sum += 10000; break;
    default: sum += 100000;
    }
    return sum;
}

static __attribute__((noinline)) long long loops(int n)
{
    long long sum = 0;
    for (int i = 0; i < n; i++) {
        if (i % 3 == 0) continue;
        for (int j = i; j > 0; j /= 2) {
            if (j == 5) break;
            sum += i * j;
        }
        if (sum > 100000) goto out;
    }
    int k = 0;
    do { sum -= k; } while (++k < n);
out:
    while (n-- > 0 && (sum & 1) == 0) sum >>= 1;
    return sum;
}

static __attribute__((noinline)) long long interpreter(const unsigned char *code, long long value)
{
    static void *const table[] = { &&op_add, &&op_double, &&op_negate, &&op_skip, &&op_halt };
    int pc = 0;
    goto *table[code[pc]];
op_add:
    value += code[pc + 1];
    pc += 2;
    goto *table[code[pc]];
op_double:
    value *= 2;
    pc += 1;
    goto *table[code[pc]];
op_negate:
    value = -value;
    pc += 1;
    goto *table[code[pc]];
op_skip:
    pc += 2 + code[pc + 1];
    goto *table[code[pc]];
op_halt:
    return value;
}

static __attribute__((noinline)) int logic(int a, int b, int c)
{
    return (a && b) + 2 * (a || c) + 4 * (!a ? b : c) + 8 * ((a > b) == (b > c)) + 16 * (a ? (b ? 1 : 2) : (c ? 3 : 4));
}

void run(void)
{
    for (int i = -2; i < 10; i++) emit(dense(i));
    static const int keys[] = { -1000000, -5, 0, 17, 1000, 65536, 2000000000, 1, -6, 999, 65537 };
    for (unsigned i = 0; i < sizeof(keys) / sizeof(keys[0]); i++) emit(sparse(keys[i]));
    static const long long wides[] = { 0x100000000LL, 0x100000001LL, 0x100000004LL, 0x100000005LL, -1LL, 1LL, 0LL, 0x7FFFFFFFFFFFFFFFLL, 4LL, 0x200000003LL };
    for (unsigned i = 0; i < sizeof(wides) / sizeof(wides[0]); i++) emit(wide(wides[i]));
    for (int i = 0; i < 256; i += 3) emit(narrow((unsigned char)i));
    emit(narrow(200) + narrow(255) + narrow(0));
    for (int i = 0; i < 9; i++) emit(fallthrough(i));
    for (int i = 0; i < 40; i += 7) emit(loops(i));
    static const unsigned char code[] = { 0, 5, 1, 3, 2, 99, 99, 2, 0, 7, 1, 4 };
    emit(interpreter(code, 3));
    for (int i = 0; i < 27; i++) emit(logic(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1));
}
