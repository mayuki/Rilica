// One of two values by a condition, where a compiler makes no branch of it (a select): of every type, one inside
// another, in a loop, with a value that a call made, and the subtraction that stops at zero in every width.
extern void emit(long long value);

static int seen;

static __attribute__((noinline)) int note(int value)
{
    seen = seen * 3 + value;
    return value;
}

static __attribute__((noinline)) int pick(int c, int a, int b) { return c ? a : b; }
static __attribute__((noinline)) long long pick_long(int c, long long a, long long b) { return c > 2 ? a : b; }
static __attribute__((noinline)) double pick_double(double x, double a, double b) { return x < 0.5 ? a : b; }
static __attribute__((noinline)) float pick_float(float x, float a, float b) { return x < 0.5f ? a : b; }
static __attribute__((noinline)) const int *pick_pointer(int c, const int *a, const int *b) { return c & 1 ? a : b; }
static __attribute__((noinline)) unsigned char pick_byte(unsigned c, unsigned char a, unsigned char b) { return c > 7 ? a : b; }

// A select whose values are selects, and whose condition is one
static __attribute__((noinline)) int nested(int a, int b, int c)
{
    int low = a < b ? a : b;
    int high = a < b ? b : a;
    return (c > 0 ? low : high) + 3 * ((a ^ b) & 1 ? (c & 2 ? a : c) : (c & 4 ? b : low)) + ((a > c ? b : c) > 3 ? high : c);
}

// The value that is not taken was computed all the same: the call is made whatever the condition
static __attribute__((noinline)) int called(int c, int a, int b)
{
    int first = note(a);
    int second = note(b);
    return c ? first + 1 : second + 2;
}

// In a loop, where the value of one turn is the next turn's
static __attribute__((noinline)) long long clamp_sum(const int *values, int count, int low, int high)
{
    long long sum = 0;
    int best = low;
    for (int i = 0; i < count; i++) {
        int v = values[i];
        v = v < low ? low : v;
        v = v > high ? high : v;
        best = v > best ? v : best;
        sum += (v & 1 ? v : -v) + (best == v ? i : 0);
    }

    return sum * 100 + best;
}

static __attribute__((noinline)) unsigned char sub_8(unsigned char a, unsigned char b) { return a > b ? a - b : 0; }
static __attribute__((noinline)) unsigned short sub_16(unsigned short a, unsigned short b) { return a > b ? a - b : 0; }
static __attribute__((noinline)) unsigned sub_32(unsigned a, unsigned b) { return a > b ? a - b : 0; }
static __attribute__((noinline)) unsigned long long sub_64(unsigned long long a, unsigned long long b) { return a > b ? a - b : 0; }

// What zlib does to its table of positions when its window moves
static __attribute__((noinline)) void slide(unsigned short *table, int count, unsigned by)
{
    unsigned short *p = table + count;
    do {
        unsigned m = *--p;
        *p = (unsigned short)(m >= by ? m - by : 0);
    } while (--count);
}

void run(void)
{
    static const int row[] = { 5, -9, 12, 40, -30, 7, 0, 8, 1000, -1000 };
    for (int c = -1; c <= 9; c++) {
        emit(pick(c, 10, 20));
        emit(pick_long(c, 0x123456789ALL, -0x7654321012LL));
        emit((long long)(pick_double(c * 0.25, 1.5, -2.5) * 4));
        emit((long long)(pick_float(c * 0.25f, 3.5f, -4.5f) * 4));
        emit(*pick_pointer(c, &row[2], &row[3]));
        emit(pick_byte((unsigned)c, 200, 100));
        emit(called(c & 1, c, c + 5));
        emit(seen);
        for (int a = -2; a <= 4; a += 3) {
            for (int b = -1; b <= 5; b += 2) emit(nested(a, b, c));
        }
    }

    emit(clamp_sum(row, 10, -10, 30));
    emit(clamp_sum(row, 10, 3, 4));
    emit(clamp_sum(row + 4, 1, 0, 0));

    static const unsigned long long edges[] = { 0, 1, 2, 0x7F, 0x80, 0xFF, 0x100, 0x7FFF, 0x8000, 0xFFFF, 0x10000,
        0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x100000000, 0x7FFFFFFFFFFFFFFF, 0x8000000000000000, 0xFFFFFFFFFFFFFFFF };
    for (int i = 0; i < 18; i++) {
        for (int j = 0; j < 18; j++) {
            unsigned long long a = edges[i], b = edges[j];
            emit(sub_8((unsigned char)a, (unsigned char)b));
            emit(sub_16((unsigned short)a, (unsigned short)b));
            emit(sub_32((unsigned)a, (unsigned)b));
            emit((long long)sub_64(a, b));
        }
    }

    static unsigned short table[16];
    for (int i = 0; i < 16; i++) table[i] = (unsigned short)(i * 4099);
    slide(table, 16, 32768);
    for (int i = 0; i < 16; i++) emit(table[i]);
    slide(table, 15, 5);
    for (int i = 0; i < 16; i++) emit(table[i]);

    // A partial group and full groups, including a subtraction wider than the entries.
    for (int i = 0; i < 18; i++) {
        for (int j = 0; j < 16; j++) table[j] = (unsigned short)edges[j + 2];
        slide(table + 1, 13, (unsigned)edges[i]);
        for (int j = 0; j < 16; j++) emit(table[j]);
    }
}
